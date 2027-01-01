using System.Text.Json;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Core.Protocol;
using Roy.Infrastructure.Calls;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;
using Roy.Platform.Desktop;

namespace Roy.Desktop;

/// <summary>
/// Сквозной прогон звонка между двумя экземплярами приложения (PoC этапа 0, §5.10):
/// один экземпляр звонит, второй отвечает. Сигналинг идёт по P2P-каналу (call.*),
/// медиа — напрямую по WebRTC с DTLS-SRTP, принятый поток пишется в WebM.
/// </summary>
internal static class CallHost
{
    public static async Task<int> RunAsync(CallOptions options, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(options.ExchangeDirectory);

        var paths = new DesktopAppPaths();
        var secrets = DesktopSecretStore.Create(paths.DataDirectory);
        using var store = new LiteDbLocalStore(paths.DatabasePath);
        var signer = new SodiumEd25519Signer();
        var keys = new SodiumKeyGenerator();
        var vault = new SodiumIdentityVault(keys, secrets, store);
        var clock = new SystemClock();

        await using var transport = new LibP2pSyncTransport(listenHost: "0.0.0.0", advertisedHost: options.AdvertisedHost);
        await transport.StartAsync(cancellationToken).ConfigureAwait(false);

        // Личность и личный канал устройства (ID-01).
        var bootstrap = new BootstrapIdentity(vault, store, signer, clock);
        var identity = await bootstrap.RunAsync(cancellationToken).ConfigureAwait(false);

        string channelId;
        string peerPeerId;

        if (options.Role == CallScenarioRole.Caller)
        {
            channelId = identity.Identity.ChannelId;
            transport.SubscribeChannel(channelId);

            // Самодостаточное приглашение: второй экземпляр войдёт в этот же канал (§8.1).
            var invite = await new CreateChannelInvite(store, vault, signer, clock)
                .RunAsync(channelId, [transport.ListenAddress], cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (invite is null)
            {
                Console.Error.WriteLine("Приглашение в канал не создано.");
                return 2;
            }

            await File.WriteAllTextAsync(
                Path.Combine(options.ExchangeDirectory, CallOptions.InviteFileName),
                invite.ToUri(),
                cancellationToken).ConfigureAwait(false);

            // Адрес вызываемого приходит из файла: обмен ролями вне полосы, как в инвайте.
            var peerAddress = await WaitForFileAsync(
                Path.Combine(options.ExchangeDirectory, CallOptions.PeerFileName),
                options.TimeoutSeconds,
                cancellationToken).ConfigureAwait(false);
            transport.AddPeer(peerAddress);
            peerPeerId = CallTopic.PeerIdOf(peerAddress);

            // Состав канала: вызываемый включается в список авторов. Без этого его
            // сигналы звонка не проходят проверку отправителя (CA-03, AU-02).
            var peerKey = await WaitForFileAsync(
                Path.Combine(options.ExchangeDirectory, CallOptions.PeerKeyFileName),
                options.TimeoutSeconds,
                cancellationToken).ConfigureAwait(false);

            var roster = new ManageAuthors(store, vault, signer, clock, transport);
            var added = await roster.AddAuthorAsync(
                channelId,
                peerKey,
                ManifestRoles.Author,
                cancellationToken).ConfigureAwait(false);

            if (!added.Applied)
            {
                Console.Error.WriteLine("Вызываемый не включён в состав авторов: " + added.Error);
                return 2;
            }
        }
        else
        {
            var link = await WaitForFileAsync(
                Path.Combine(options.ExchangeDirectory, CallOptions.InviteFileName),
                options.TimeoutSeconds,
                cancellationToken).ConfigureAwait(false);

            var accepted = await new AcceptInvite(store, signer, clock, vault, transport)
                .RunAsync(link, cancellationToken).ConfigureAwait(false);

            if (!accepted.Accepted || string.IsNullOrEmpty(accepted.ChannelId))
            {
                Console.Error.WriteLine("Приглашение не принято: " + accepted.Error);
                return 2;
            }

            channelId = accepted.ChannelId;
            transport.SubscribeChannel(channelId);

            await File.WriteAllTextAsync(
                Path.Combine(options.ExchangeDirectory, CallOptions.PeerFileName),
                transport.ListenAddress,
                cancellationToken).ConfigureAwait(false);

            // Ключ устройства вызываемого: владелец канала включит его в состав авторов.
            await File.WriteAllTextAsync(
                Path.Combine(options.ExchangeDirectory, CallOptions.PeerKeyFileName),
                CallSignalEnvelope.KeyText(identity.Identity.Keys.Ed25519PublicKey),
                cancellationToken).ConfigureAwait(false);

            // Адрес вызывающего приходит из инвайта: по нему известен идентификатор пира.
            peerPeerId = accepted.EntryPoints is { Count: > 0 }
                ? CallTopic.PeerIdOf(accepted.EntryPoints[0])
                : string.Empty;
        }

        var scenario = new NetworkCallScenario(
            transport,
            new CallSignalAuthenticator(vault, signer, store, store),
            options.Ice);
        var report = await scenario.RunAsync(
            new NetworkCallRequest(
                options.Role,
                options.ResponseMode,
                channelId,
                peerPeerId,
                options.Width,
                options.Height,
                options.FrameRate,
                options.DurationSeconds,
                options.TimeoutSeconds,
                options.WebmPath),
            cancellationToken).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });

        if (!string.IsNullOrWhiteSpace(options.ReportPath))
        {
            var directory = Path.GetDirectoryName(options.ReportPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(options.ReportPath, json, cancellationToken).ConfigureAwait(false);
        }

        Console.WriteLine(json);
        return report.Ok ? 0 : 1;
    }

    /// <summary>Ожидание файла обмена: инвайт или адрес пира.</summary>
    private static async Task<string> WaitForFileAsync(string path, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                var content = (await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)).Trim();
                if (!string.IsNullOrEmpty(content))
                {
                    return content;
                }
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("Файл не появился за отведённое время: " + path);
    }
}
