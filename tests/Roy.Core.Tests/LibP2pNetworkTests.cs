using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.Feed;
using Roy.Application.UseCases;
using Roy.Core.Channels;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Реальная сеть libp2p: два узла обмениваются подписанными событиями через gossipsub
/// и докачивают недостающие данные по запросу (§5.5, §8.2 шаги 3–4).
/// </summary>
public sealed class LibP2pNetworkTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "libp2p-" + Guid.NewGuid().ToString("N"));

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
    public async Task Два_узла_libp2p_обмениваются_подписанным_постом()
    {
        var ct = TestContext.Current.CancellationToken;
        var network = await CreateNetworkAsync(ct);

        // Узел A публикует пост в сети.
        var publishA = new PublishTextPost(network.StoreA, network.VaultA, network.Signer, network.Clock);
        var post = await publishA.RunAsync("Сообщение через gossipsub", ct);

        // Узел B принимает событие и проверяет подпись.
        var syncB = new SyncChannelEvents(network.StoreB, network.TransportB, network.Signer, network.Clock, network.TransportB);
        var report = await ExchangeAsync(
            async () => await network.TransportA.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Event, post.Channel, post.ToJson()), ct),
            async () => await syncB.RunAsync(ct),
            r => r.Accepted > 0,
            ct);

        Assert.True(report.Accepted >= 1, $"Событие не принято: отклонено {report.Rejected}: {string.Join(", ", report.Rejections)}");

        var feed = await new ReadFeed(network.StoreB).RunAsync(null, ct);
        var item = Assert.Single(feed);
        Assert.Equal("Сообщение через gossipsub", item.Text);
        Assert.Equal(network.ChannelId, item.ChannelId);
    }

    [Fact]
    public async Task Запрос_недостающего_события_приводит_к_докачке()
    {
        var ct = TestContext.Current.CancellationToken;
        var network = await CreateNetworkAsync(ct);

        // Узел A хранит событие, но в сеть его не отдавал.
        var publishA = new PublishTextPost(network.StoreA, network.VaultA, network.Signer, network.Clock);
        var post = await publishA.RunAsync("Событие для докачки", ct);

        var syncA = new SyncChannelEvents(network.StoreA, network.TransportA, network.Signer, network.Clock, network.TransportA);
        var syncB = new SyncChannelEvents(network.StoreB, network.TransportB, network.Signer, network.Clock, network.TransportB);

        var deadline = DateTime.UtcNow.AddSeconds(60);
        SyncReport reportA = new();
        SyncReport reportB = new();

        // Узел B просит недостающее собыение, узел A отвечает (§8.2, шаг 4).
        while (DateTime.UtcNow < deadline && reportB.Accepted == 0)
        {
            await network.TransportB.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Request, network.ChannelId, RequestPayload(post.Id)), ct);
            await Task.Delay(400, ct);

            reportA = await syncA.RunAsync(ct);
            await Task.Delay(200, ct);
            reportB = await syncB.RunAsync(ct);
        }

        Assert.True(reportA.RequestsAnswered >= 1, $"Узел A не ответил на запрос: {string.Join(", ", reportA.Rejections)}");
        Assert.True(reportB.Accepted >= 1, $"Узел B не получил событие: {string.Join(", ", reportB.Rejections)}");
    }

    [Fact]
    public async Task Два_узла_libp2p_обмениваются_каналом_постом_и_комментарием()
    {
        var ct = TestContext.Current.CancellationToken;
        var network = await CreateNetworkAsync(ct);

        var identityB = await network.VaultB.GetOrCreateAsync(ct);

        var syncA = new SyncChannelEvents(network.StoreA, network.TransportA, network.Signer, network.Clock, network.TransportA);
        var syncB = new SyncChannelEvents(network.StoreB, network.TransportB, network.Signer, network.Clock, network.TransportB);

        // Шаг 1. Владелец включает второе устройство в состав авторов: новая эпоха манифеста (AU-02).
        var roster = await new ManageAuthors(network.StoreA, network.VaultA, network.Signer, network.Clock, network.TransportA)
            .AddAuthorAsync(network.ChannelId, identityB.Fingerprint, ManifestRoles.Author, ct);
        Assert.True(roster.Applied, roster.Error);
        Assert.Equal(2, roster.Epoch);

        // Второй узел принимает обновлённый манифест из сети (§8.2, шаг 0).
        var publishManifest = new PublishManifest(network.StoreA, network.VaultA, network.Signer, network.Clock, network.TransportA);
        var deadline = DateTime.UtcNow.AddSeconds(90);
        var manifestB = await network.StoreB.LoadManifestAsync(network.ChannelId, ct);

        while (DateTime.UtcNow < deadline && (manifestB?.Authors.Count ?? 0) < 2)
        {
            await publishManifest.RunAsync(network.ChannelId, ct);
            await Task.Delay(400, ct);
            await syncB.RunAsync(ct);
            manifestB = await network.StoreB.LoadManifestAsync(network.ChannelId, ct);
        }

        Assert.NotNull(manifestB);
        Assert.Equal(2, manifestB!.Authors.Count);
        Assert.Equal(ManifestRoles.Author, manifestB.RoleOf(identityB.Fingerprint));

        // Шаг 2. Владелец публикует новость в канале и отправляет её в сеть.
        var post = await new PublishTextPost(network.StoreA, network.VaultA, network.Signer, network.Clock)
            .RunInChannelAsync("Новость владельца канала", network.ChannelId, ct);

        var feedB = await ExchangeUntilAsync(
            async () => await network.TransportA.PublishAsync(post, ct),
            syncB,
            network.StoreB,
            item => item.Text == "Новость владельца канала",
            ct);
        Assert.Contains(feedB, item => item.Text == "Новость владельца канала");

        // Шаг 3. Второй узел отвечает комментарием (CM-02) и публикует его в сети.
        var comment = await new PublishComment(network.StoreB, network.VaultB, network.Signer, network.Clock)
            .RunInChannelAsync(post.Id, "Комментарий второго узла", network.ChannelId, ct);

        var feedA = await ExchangeUntilAsync(
            async () => await network.TransportB.PublishAsync(comment, ct),
            syncA,
            network.StoreA,
            item => item.CommentCount == 1,
            ct);

        var item = Assert.Single(feedA, i => i.Text == "Новость владельца канала");
        Assert.Equal(1, item.CommentCount);
    }

    /// <summary>
    /// Публикует событие в сеть и забирает ленту узла, пока условие не выполнится.
    /// Публикация повторяется: gossipsub отбрасывает сообщение, если подписчик ещё не готов.
    /// </summary>
    private static async Task<IReadOnlyList<FeedItem>> ExchangeUntilAsync(
        Func<Task> publish,
        SyncChannelEvents sync,
        LiteDbLocalStore store,
        Func<FeedItem, bool> predicate,
        CancellationToken cancellationToken,
        int timeoutSeconds = 90)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);

        while (DateTime.UtcNow < deadline)
        {
            await publish();
            await Task.Delay(400, cancellationToken);
            await sync.RunAsync(cancellationToken);

            var feed = await new ReadFeed(store).RunAsync(null, cancellationToken);
            if (feed.Any(predicate))
            {
                return feed;
            }
        }

        return await new ReadFeed(store).RunAsync(null, cancellationToken);
    }

    private static JsonObject RequestPayload(string id) => new()
    {
        ["v"] = ProtocolVersion.Current,
        ["ids"] = new JsonArray((JsonNode?)id),
    };

    private static async Task<SyncReport> ExchangeAsync(
        Func<Task> publish,
        Func<Task<SyncReport>> receive,
        Func<SyncReport, bool> done,
        CancellationToken cancellationToken,
        int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        SyncReport report = new();

        while (DateTime.UtcNow < deadline)
        {
            await publish();
            await Task.Delay(400, cancellationToken);
            report = await receive();

            if (done(report))
            {
                break;
            }
        }

        return report;
    }

    private async Task<Network> CreateNetworkAsync(CancellationToken cancellationToken)
    {
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        var storeA = new LiteDbLocalStore(Path.Combine(_root, "a.db"));
        var storeB = new LiteDbLocalStore(Path.Combine(_root, "b.db"));
        _storeA = storeA;
        _storeB = storeB;

        var vaultA = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeA);
        var vaultB = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeB);

        var transportA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var transportB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.Add(transportA);
        _transports.Add(transportB);

        await transportA.StartAsync(cancellationToken);
        await transportB.StartAsync(cancellationToken);

        Assert.True(transportA.ListenPort > 0, "Узел A не получил порт прослушивания.");
        Assert.True(transportB.ListenPort > 0, "Узел B не получил порт прослушивания.");

        // Узел A создаёт личный канал и манифест.
        var bootstrap = await new BootstrapIdentity(vaultA, storeA, signer, clock).RunAsync(cancellationToken);
        var channelId = bootstrap.Identity.ChannelId;
        var manifestSignature = await storeA.LoadManifestSignatureAsync(channelId, cancellationToken);
        Assert.NotNull(manifestSignature);

        // Инвайт самодостаточен: несёт манифест и точку входа (§8.1).
        var invite = ChannelInvite.FromManifest(
            bootstrap.Manifest,
            manifestSignature!,
            [transportA.ListenAddress],
            DateTimeOffset.UtcNow.AddHours(24),
            singleUse: false);

        var signedInvite = invite.Sign(
            signer,
            bootstrap.Identity.Keys.Ed25519SecretKey,
            bootstrap.Identity.Keys.Ed25519PublicKey);

        var acceptB = new AcceptInvite(storeB, signer, clock, vaultB, transportB);
        var accepted = await acceptB.RunAsync(signedInvite.ToUri(), cancellationToken);
        Assert.True(accepted.Accepted, accepted.Error);

        // Подписки на топики канала и соединение пиров (§8.2, шаги 1–2).
        transportA.SubscribeChannel(channelId);
        transportB.SubscribeChannel(channelId);
        transportB.AddPeer(transportA.ListenAddress);
        transportA.AddPeer(transportB.ListenAddress);

        return new Network(storeA, storeB, vaultA, vaultB, signer, clock, transportA, transportB, channelId);
    }

    private sealed record Network(
        LiteDbLocalStore StoreA,
        LiteDbLocalStore StoreB,
        SodiumIdentityVault VaultA,
        SodiumIdentityVault VaultB,
        SodiumEd25519Signer Signer,
        SystemClock Clock,
        LibP2pSyncTransport TransportA,
        LibP2pSyncTransport TransportB,
        string ChannelId);
}
