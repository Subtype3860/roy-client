using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Channels;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;
using SkiaSharp;

namespace Roy.Core.Tests;

/// <summary>
/// Раздача медиаобъекта по P2P (PoC этапа 0, §5.7, §8.5, AC-03): публикация поста с фото,
/// объявление раздачи, запрос кусков у пира, проверка хешей и сборка файла.
/// </summary>
public sealed class MediaShareTests : IDisposable
{
    // Длина куска по BEP 52: степень двойки, не меньше 16 КиБ.
    private const int PieceLength = 16 * 1024;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "medias-" + Guid.NewGuid().ToString("N"));

    private readonly List<LibP2pSyncTransport> _transports = [];

    private LiteDbLocalStore? _storeA;

    private LiteDbLocalStore? _storeB;

    public void Dispose()
    {
        foreach (var transport in _transports)
        {
            transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _storeA?.Dispose();
        _storeB?.Dispose();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Узел_получает_фото_по_P2P_и_проверяет_хеши()
    {
        var ct = TestContext.Current.CancellationToken;

        var eventsA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var eventsB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var mediaA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var mediaB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.AddRange([eventsA, eventsB, mediaA, mediaB]);

        foreach (var transport in _transports)
        {
            await transport.StartAsync(ct);
        }

        var storeA = new LiteDbLocalStore(Path.Combine(_root, "a.db"));
        var storeB = new LiteDbLocalStore(Path.Combine(_root, "b.db"));
        _storeA = storeA;
        _storeB = storeB;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();
        var vaultA = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeA);
        var vaultB = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeB);

        // Узел A создаёт канал, узел B принимает приглашение.
        var bootstrap = await new BootstrapIdentity(vaultA, storeA, signer, clock).RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;
        var manifestSignature = await storeA.LoadManifestSignatureAsync(channelId, ct);
        Assert.NotNull(manifestSignature);

        var invite = ChannelInvite.FromManifest(
            bootstrap.Manifest,
            manifestSignature!,
            [eventsA.ListenAddress],
            DateTimeOffset.UtcNow.AddHours(24),
            singleUse: false);

        var signedInvite = invite.Sign(signer, bootstrap.Identity.Keys.Ed25519SecretKey, bootstrap.Identity.Keys.Ed25519PublicKey);
        var accepted = await new AcceptInvite(storeB, signer, clock, vaultB, eventsB).RunAsync(signedInvite.ToUri(), ct);
        Assert.True(accepted.Accepted, accepted.Error);

        eventsA.SubscribeChannel(channelId);
        eventsB.SubscribeChannel(channelId);
        eventsB.AddPeer(eventsA.ListenAddress);
        eventsA.AddPeer(eventsB.ListenAddress);

        // Рой медиа — отдельные узлы: раздача медиа не смешивается с потоком событий (§4.2).
        mediaA.SubscribeChannel(channelId);
        mediaB.SubscribeChannel(channelId);
        mediaB.AddPeer(mediaA.ListenAddress);
        mediaA.AddPeer(mediaB.ListenAddress);

        var cacheA = new FileMediaCache(Path.Combine(_root, "cache-a"));
        var cacheB = new FileMediaCache(Path.Combine(_root, "cache-b"));
        var shareA = new MediaExchange(cacheA, mediaA);
        var shareB = new MediaExchange(cacheB, mediaB);

        // Публикация фото: конвертация в WebP, хеши и описание раздачи в событии.
        var publish = new PublishMediaPost(storeA, vaultA, signer, clock, new Roy.Infrastructure.Media.SkiaMediaPipeline());
        var source = CreatePng(1600, 1200);
        var published = await publish.RunAsync("Новость с фотографией", [source], ct, PieceLength);
        Assert.True(published.Published, published.Error);

        var attachment = published.Attachments![0];
        // Отправитель раскладывает файл на куски и объявляет раздачу.
        var photo = await ConvertAsync(new Roy.Infrastructure.Media.SkiaMediaPipeline(), source);
        var offer = await shareA.ShareAsync(channelId, attachment.Id, photo, PieceLength, ct);
        Assert.Equal(attachment.Sha256, offer.Sha256);

        // Событие поста доходит до второго узла.
        var syncA = new SyncChannelEvents(storeA, eventsA, signer, clock, eventsA);
        var syncB = new SyncChannelEvents(storeB, eventsB, signer, clock, eventsB);

        var deadline = DateTime.UtcNow.AddSeconds(90);
        JsonObject? received = null;
        while (DateTime.UtcNow < deadline && received is null)
        {
            await eventsA.PublishAsync(published.Event!, ct);
            await Task.Delay(400, ct);
            await syncB.RunAsync(ct);

            var stored = await storeB.LoadEventAsync(published.Event!.Id, ct);
            if (stored is not null)
            {
                received = stored.Event.Payload;
            }
        }

        Assert.NotNull(received);

        // Второй узел строит предложение по медиаинфо события и запрашивает куски.
        var media = received!["media"]!.AsArray();
        var item = media[0]!.AsObject();
        var metainfo = item["metainfo"]!.AsObject();
        var files = metainfo["files"]!.AsArray();
        var pieceLayer = Convert.FromBase64String(files[0]!.AsObject()["pieceLayer"]!.GetValue<string>()!);
        var expectedPieces = new List<byte[]>();
        for (var offset = 0; offset + 32 <= pieceLayer.Length; offset += 32)
        {
            expectedPieces.Add(pieceLayer.AsSpan(offset, 32).ToArray());
        }

        var mediaId = item["id"]!.GetValue<string>()!;
        var peerOffer = new MediaOffer(
            mediaId,
            metainfo["infohash"]!.GetValue<string>()!,
            item["sha256"]!.GetValue<string>()!,
            item["size"]!.GetValue<long>(),
            PieceLength,
            expectedPieces.Count);

        // Отправитель обслуживает запросы кусков, пока идёт приём.
        var stopServing = false;
        var pump = PumpAsync(shareA, TestContext.Current.CancellationToken, () => stopServing);

        var fetched = await shareB.FetchAsync(channelId, peerOffer, expectedPieces, ct);

        stopServing = true;
        await pump;


        Assert.True(fetched.Received, fetched.Error);
        Assert.NotNull(fetched.Content);

        // Собранный файл совпадает с исходным и проходит валидацию (§5.8).
        Assert.Equal(attachment.Sha256, Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(fetched.Content!)).ToLowerInvariant());

        var validation = MediaValidator.ValidatePhoto(fetched.Content!);
        Assert.True(validation.Accepted, validation.Error);
        Assert.Empty(validation.NotesList);
    }

    /// <summary>Фоновая отдача кусков пиру, пока идёт приём.</summary>
    private static Task PumpAsync(MediaExchange exchange, CancellationToken cancellationToken, Func<bool> stop)
    {
        return Task.Run(async () =>
        {
            while (!stop() && !cancellationToken.IsCancellationRequested)
            {
                await exchange.PumpAsync(cancellationToken);
                await Task.Delay(150, cancellationToken);
            }
        });
    }

    private static async Task<byte[]> ConvertAsync(
        Roy.Infrastructure.Media.SkiaMediaPipeline pipeline,
        byte[] source)
    {
        var result = pipeline.ConvertPhoto(source);
        Assert.NotNull(result);
        await Task.CompletedTask;
        return result!.Photo;
    }

    private static byte[] CreatePng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(40, 90, 120));
            using var paint = new SKPaint { Color = new SKColor(240, 210, 90) };
            canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) / 5f, paint);

            // Шум: после сжатия WebP должен быть больше одного куска, чтобы проверка
            // шла по слою кусков из медиаинфо, а не только по SHA-256 всего файла.
            var random = new Random(20240214);
            using var noise = new SKPaint();
            for (var i = 0; i < 4000; i++)
            {
                noise.Color = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), 255);
                canvas.DrawCircle(random.Next(width), random.Next(height), 3, noise);
            }
        }

        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }
}
