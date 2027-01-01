using System.Text;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Провайдер манифеста (§8.2, шаг 0, AU-08): владелец публикует манифест в DHT
/// и остаётся его провайдером, подписчик получает манифест и сверяет подпись.
/// </summary>
public sealed class ManifestProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "manifest-" + Guid.NewGuid().ToString("N"));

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
    public void Ключ_манифеста_в_DHT_имеет_собственный_префикс()
    {
        Assert.Equal("roy-manifest-v1/chan:abc", ChannelManifest.ManifestKey("chan:abc"));
    }

    [Fact]
    public async Task Манифест_публикуется_в_DHT_и_находится_другим_узлом()
    {
        var ct = TestContext.Current.CancellationToken;
        var network = await CreateNetworkAsync(ct);

        // Владелец публикует манифест в DHT и становится его провайдером (§8.2, шаг 0).
        var published = await new PublishManifest(
                network.StoreA,
                network.VaultA,
                network.Signer,
                network.Clock,
                network.TransportA)
            .RunAsync(network.ChannelId, ct);

        Assert.True(published, "Владелец не опубликовал манифест своего канала.");

        var trusted = await network.StoreA.LoadManifestAsync(network.ChannelId, ct);
        Assert.NotNull(trusted);

        byte[]? downloaded = null;
        var deadline = DateTime.UtcNow.AddSeconds(90);

        while (DateTime.UtcNow < deadline && downloaded is null)
        {
            downloaded = await network.TransportB.DownloadManifestAsync(network.ChannelId, ct);

            if (downloaded is null)
            {
                await Task.Delay(500, ct);
            }
        }

        Assert.NotNull(downloaded);

        // Манифест из DHT подписан владельцем и совпадает с его манифестом.
        var json = JsonNode.Parse(downloaded!) as JsonObject;
        Assert.NotNull(json);
        Assert.True(SignedEvent.TryFromWire(json!, out var evt, out _));
        Assert.NotNull(evt);

        var candidate = ManifestDocument.Parse(evt!);
        Assert.NotNull(candidate);
        Assert.Equal(trusted!.Name, candidate!.Name);
        Assert.True(ManifestDocument.Verify(evt!, network.Signer, trusted.Owner.Ed25519PublicKey));
    }

    [Fact]
    public async Task Устройство_становится_провайдером_манифеста_в_DHT()
    {
        var ct = TestContext.Current.CancellationToken;
        var network = await CreateNetworkAsync(ct);

        await new PublishManifest(
                network.StoreA,
                network.VaultA,
                network.Signer,
                network.Clock,
                network.TransportA)
            .RunAsync(network.ChannelId, ct);

        IReadOnlyList<string> providers = [];
        var deadline = DateTime.UtcNow.AddSeconds(90);

        while (DateTime.UtcNow < deadline && !providers.Contains(network.TransportA.PeerId, StringComparer.Ordinal))
        {
            providers = await network.TransportB.FindManifestProvidersAsync(network.ChannelId, ct);

            if (!providers.Contains(network.TransportA.PeerId, StringComparer.Ordinal))
            {
                await Task.Delay(500, ct);
            }
        }

        Assert.Contains(network.TransportA.PeerId, providers);
    }

    [Fact]
    public async Task Манифест_из_DHT_с_чужой_подписью_не_применяется()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        using var store = new LiteDbLocalStore(Path.Combine(_root, "trusted.db"));

        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);
        var trusted = await store.LoadManifestAsync(bootstrap.Identity.ChannelId, ct);
        Assert.NotNull(trusted);

        // Чужой владелец подписывает манифест с тем же идентификатором канала.
        var stranger = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var strangerIdentity = await stranger.GetOrCreateAsync(ct);
        var foreign = new ChannelManifest(
            bootstrap.Identity.ChannelId,
            ProtocolVersion.Current,
            Epoch: 9,
            Owner: new ManifestOwner(
                KeyFingerprint.Create(strangerIdentity.Keys.Ed25519PublicKey),
                KeyFingerprint.Create(strangerIdentity.Keys.X25519PublicKey)),
            Name: "Чужой канал",
            Description: "Манифест, подписанный не тем ключом.",
            IdenticonSeed: strangerIdentity.Fingerprint,
            Authors:
            [
                new ManifestAuthor(
                    KeyFingerprint.Create(strangerIdentity.Keys.Ed25519PublicKey),
                    KeyFingerprint.Create(strangerIdentity.Keys.X25519PublicKey),
                    ManifestRoles.Owner)
            ],
            Posting: ChannelManifest.DefaultPostingPolicy,
            CreatedAt: clock.UtcNow);

        var signed = ManifestDocument.Sign(
            foreign,
            signer,
            strangerIdentity.Keys.Ed25519SecretKey,
            strangerIdentity.Keys.Ed25519PublicKey);

        var network = new ManifestNetworkTransport(Encoding.UTF8.GetBytes(signed.ToJson().ToJsonString()));
        var sync = new SyncChannelEvents(store, network, signer, clock, network);

        var report = await sync.RunAsync(ct);

        Assert.Equal(0, report.ManifestsApplied);
        Assert.Contains("manifest-bad-signature", report.Rejections);

        // Локальный манифест остался прежним: подмена владельца не применяется.
        var current = await store.LoadManifestAsync(bootstrap.Identity.ChannelId, ct);
        Assert.NotNull(current);
        Assert.Equal(trusted!.Name, current!.Name);
        Assert.True(current.IsOwnerKey(trusted.Owner.Ed25519PublicKey));
    }

    [Fact]
    public async Task Запрос_манифеста_у_провайдера_уходит_в_сеть()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        using var store = new LiteDbLocalStore(Path.Combine(_root, "request.db"));
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);

        // Значения манифеста в DHT нет, но провайдер известен: запрашиваем у него.
        var network = new ManifestNetworkTransport(null, ["другой-пир"]);
        var sync = new SyncChannelEvents(store, network, signer, clock, network);

        var report = await sync.RunAsync(ct);

        Assert.Equal(1, report.ManifestRequests);
        Assert.Contains(network.Published, message => message.Kind == SyncMessageKinds.ManifestRequest);
        Assert.Equal(bootstrap.Identity.ChannelId, network.Published[0].Channel);
    }

    [Fact]
    public async Task Владелец_отвечает_на_запрос_манифеста_в_топик()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        using var store = new LiteDbLocalStore(Path.Combine(_root, "answer.db"));
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);

        var network = new ManifestNetworkTransport(null);
        var publishManifest = new PublishManifest(store, vault, signer, clock, network);
        var sync = new SyncChannelEvents(store, network, signer, clock, network, null, publishManifest);

        network.Deliver(new SyncMessage(SyncMessageKinds.ManifestRequest, bootstrap.Identity.ChannelId, new JsonObject()));

        var report = await sync.RunAsync(ct);

        Assert.Equal(1, report.ManifestsAnswered);

        var answer = Assert.Single(network.Published, message => message.Kind == SyncMessageKinds.Event);
        Assert.True(SignedEvent.TryFromWire(answer.Payload, out var evt, out _));
        Assert.NotNull(evt);
        Assert.Equal(EventTypes.ChannelManifest, evt!.Type);
    }

    /// <summary>Транспорт с одним манифестом в DHT: сеть в тесте не нужна.</summary>
    private sealed class ManifestNetworkTransport : INetworkSyncTransport
    {
        private readonly byte[]? _manifest;
        private readonly IReadOnlyList<string> _providers;
        private readonly Queue<SyncMessage> _inbox = new();

        public ManifestNetworkTransport(byte[]? manifest, IReadOnlyList<string>? providers = null, string peerId = "fake-peer")
        {
            _manifest = manifest;
            _providers = providers ?? [];
            PeerId = peerId;
        }

        /// <summary>Сообщения, отправленные приложением.</summary>
        public List<SyncMessage> Published { get; } = [];

        /// <summary>Входящее сообщение из сети.</summary>
        public void Deliver(SyncMessage message) => _inbox.Enqueue(message);

        public bool IsAvailable => true;

        public string Description => "Тестовый транспорт манифеста";

        public string PeerId { get; }

        public string ListenAddress => "fake";

        public Task<byte[]?> DownloadManifestAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult(_manifest);

        public Task<IReadOnlyList<string>> FindManifestProvidersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult(_providers);

        public Task PublishManifestAsync(string channelId, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishSegmentAsync(SegmentPointer pointer, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishChannelHeadsAsync(ChannelHeads heads, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<SegmentPointer>> FindSegmentPointersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SegmentPointer>>([]);

        public Task<byte[]?> DownloadSegmentAsync(string hash, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void AddPeer(string multiaddress)
        {
        }

        public void SubscribeChannel(string channelId)
        {
        }

        public void UnsubscribeChannel(string channelId)
        {
        }

        public void SubscribeTopic(string topicId)
        {
        }

        public void UnsubscribeTopic(string topicId)
        {
        }

        public Task PublishMessageAsync(SyncMessage message, CancellationToken cancellationToken = default)
        {
            Published.Add(message);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SyncMessage>> ReceiveMessagesAsync(CancellationToken cancellationToken = default)
        {
            var result = new List<SyncMessage>();

            while (_inbox.TryDequeue(out var message))
            {
                result.Add(message);
            }

            return Task.FromResult<IReadOnlyList<SyncMessage>>(result);
        }

        public IDisposable SubscribeMessages(string kind, Action<SyncMessage> handler) => new NoopSubscription();

        public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SignedEvent>>([]);

        private sealed class NoopSubscription : IDisposable
        {
            public void Dispose()
            {
            }
        }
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
