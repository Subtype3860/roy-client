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
/// Настоящий DHT: два узла libp2p находят указатели на сегменты журнала
/// и докачивают содержимое сегмента по хешу (§5.11, §8.2, шаг 2).
/// </summary>
public sealed class DhtSegmentTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "dht-" + Guid.NewGuid().ToString("N"));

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
    public async Task Указатель_сегмента_публикуется_в_DHT_и_читается_другим_узлом()
    {
        var ct = TestContext.Current.CancellationToken;
        var network = await CreateNetworkAsync(ct);

        var post = await new PublishTextPost(network.StoreA, network.VaultA, network.Signer, network.Clock)
            .RunInChannelAsync("Новость для сегмента", network.ChannelId, ct);

        var segments = new JournalSegments(network.StoreA, network.Signer);
        var segment = segments.Build(network.ChannelId, [post], network.Clock.UtcNow)[0];
        var pointer = JournalSegments.PointerOf(segment);
        var content = segment.Encode();

        await network.TransportA.PublishSegmentAsync(pointer, content, ct);
        await network.TransportA.PublishChannelHeadsAsync(
            new ChannelHeads(network.ChannelId, [post.Id], [pointer], network.Clock.UtcNow),
            ct);

        // Узел B ищет указатель в DHT и докачивает сегмент по хешу.
        IReadOnlyList<SegmentPointer> found = [];
        byte[]? downloaded = null;
        var deadline = DateTime.UtcNow.AddSeconds(90);

        while (DateTime.UtcNow < deadline && downloaded is null)
        {
            found = await network.TransportB.FindSegmentPointersAsync(network.ChannelId, ct);

            if (found.Count > 0)
            {
                downloaded = await network.TransportB.DownloadSegmentAsync(found[0].SegmentHash, ct);
            }

            if (downloaded is null)
            {
                await Task.Delay(500, ct);
            }
        }

        Assert.True(found.Count > 0, "Узел B не нашёл указатель на сегмент в DHT.");
        Assert.NotNull(downloaded);
        Assert.Equal(content, downloaded);
        Assert.Equal(pointer.SegmentHash, Hashing.Sha256Hex(downloaded!));
    }

    [Fact]
    public async Task Догоняющий_пир_находит_сегмент_в_DHT_и_сохраняет_события()
    {
        var ct = TestContext.Current.CancellationToken;
        var network = await CreateNetworkAsync(ct);

        var post = await new PublishTextPost(network.StoreA, network.VaultA, network.Signer, network.Clock)
            .RunInChannelAsync("История из сегмента", network.ChannelId, ct);

        var segmentsA = new JournalSegments(network.StoreA, network.Signer);
        var syncA = new SyncChannelEvents(
            network.StoreA, network.TransportA, network.Signer, network.Clock, network.TransportA, segmentsA);

        // Узел A публикует сегмент журнала и головы канала в DHT (§5.11, §8.2, шаг 2).
        await syncA.PublishSegmentsAsync(ct);

        var segmentsB = new JournalSegments(network.StoreB, network.Signer);
        var syncB = new SyncChannelEvents(
            network.StoreB, network.TransportB, network.Signer, network.Clock, network.TransportB, segmentsB);

        var deadline = DateTime.UtcNow.AddSeconds(90);
        var received = 0;

        while (DateTime.UtcNow < deadline && received == 0)
        {
            var report = await syncB.RunAsync(ct);
            received = report.SegmentsReceived;
            await Task.Delay(500, ct);
        }

        Assert.True(received > 0, "Узел B не получил сегмент журнала по указателю из DHT.");

        // Событие сегмента прошло проверку подписи и сохранено в ленту.
        var feed = await new ReadFeed(network.StoreB).RunAsync(null, ct);
        Assert.Contains(feed, item => item.Text == "История из сегмента");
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

        transportA.SubscribeChannel(channelId);
        transportB.SubscribeChannel(channelId);
        transportB.AddPeer(transportA.ListenAddress);
        transportA.AddPeer(transportB.ListenAddress);

        return new Network(storeA, storeB, vaultA, signer, clock, transportA, transportB, channelId);
    }

    private sealed record Network(
        LiteDbLocalStore StoreA,
        LiteDbLocalStore StoreB,
        SodiumIdentityVault VaultA,
        SodiumEd25519Signer Signer,
        SystemClock Clock,
        LibP2pSyncTransport TransportA,
        LibP2pSyncTransport TransportB,
        string ChannelId);
}
