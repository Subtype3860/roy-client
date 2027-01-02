using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using SkiaSharp;

namespace Roy.Core.Tests;

/// <summary>
/// Обложка канала (§5.11, экран 06): отдельное подписанное событие channel.cover,
/// файл передаётся только по P2P, публиковать обложку может владелец.
/// </summary>
public sealed class ChannelCoverTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "cover-" + Guid.NewGuid().ToString("N"));

    private readonly List<LiteDbLocalStore> _stores = [];

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Файл кэша может быть ещё открыт: временный каталог теста не мешает.
            }
        }
    }

    [Fact]
    public async Task Обложка_публикуется_событием_channel_cover()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        var store = NewStore("owner.db");
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);

        var cache = new FileMediaCache(Path.Combine(_root, "cache"), clock);
        var exchange = new MediaExchange(cache, new FakeNetwork(), new FakeTorrentSwarm());
        var publish = new PublishChannelCover(store, vault, signer, clock, new SkiaMediaPipeline(), exchange);

        var result = await publish.RunAsync(BuildCoverImage(), ct);

        Assert.True(result.Published, result.Error);
        Assert.NotNull(result.Event);
        Assert.Equal(EventTypes.ChannelCover, result.Event!.Type);

        // Обложка сохранена: событие и описание раздачи файла.
        var cover = await store.LoadChannelCoverAsync(bootstrap.Identity.ChannelId, ct);
        Assert.NotNull(cover);
        Assert.Equal(result.Event.Id, cover!.EventId);

        var attachment = MediaAttachment.FromJson(JsonNode.Parse(cover.AttachmentJson) as JsonObject);
        Assert.NotNull(attachment);
        Assert.Equal(MediaKinds.Photo, attachment!.Kind);
        Assert.False(string.IsNullOrEmpty(attachment.Metainfo?.Infohash));
    }

    [Fact]
    public async Task Обложка_попадает_в_кэш_раздачи_по_инфохэшу()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        var store = NewStore("owner.db");
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);

        var cache = new FileMediaCache(Path.Combine(_root, "cache"), clock);
        var exchange = new MediaExchange(cache, new FakeNetwork(), new FakeTorrentSwarm());
        var publish = new PublishChannelCover(store, vault, signer, clock, new SkiaMediaPipeline(), exchange);

        var result = await publish.RunAsync(BuildCoverImage(), ct);
        Assert.True(result.Published, result.Error);

        var attachment = result.Attachments![0];
        var path = cache.FilePath(attachment.Metainfo!.Infohash);

        Assert.NotNull(path);
        Assert.True(new FileInfo(path!).Length > 0);
    }

    [Fact]
    public async Task Обложка_владельца_принимается_и_сохраняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        var store = NewStore("owner.db");
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);

        var publish = new PublishChannelCover(store, vault, signer, clock, new SkiaMediaPipeline());
        var result = await publish.RunAsync(BuildCoverImage(), ct);
        Assert.True(result.Published, result.Error);

        // Событие обложки доходит до подписчика и принимается.
        var sync = new SyncChannelEvents(store, new SingleEventTransport(result.Event!), signer, clock);
        var report = await sync.RunAsync(ct);

        Assert.Equal(1, report.CoversApplied);
        Assert.DoesNotContain("cover-not-owner", report.Rejections);
    }

    [Fact]
    public async Task Обложка_от_постороннего_не_принимается()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        var store = NewStore("owner.db");
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);

        // Автор из состава авторов канала, но не владелец: обложка ему не принадлежит.
        var strangerStore = NewStore("stranger.db");
        var stranger = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), strangerStore);
        var strangerIdentity = await stranger.GetOrCreateAsync(ct);

        var manage = new ManageAuthors(store, vault, signer, clock);
        var added = await manage.AddAuthorAsync(
            bootstrap.Identity.ChannelId,
            KeyFingerprint.Create(strangerIdentity.Keys.Ed25519PublicKey),
            ManifestRoles.Author,
            ct);
        Assert.True(added.Applied, added.Error);

        var evt = await BuildCoverEventAsync(
            bootstrap.Identity.ChannelId,
            strangerIdentity.Fingerprint,
            strangerIdentity.Keys.Ed25519SecretKey,
            strangerIdentity.Keys.Ed25519PublicKey,
            added.Epoch,
            signer,
            store,
            clock,
            ct);

        var sync = new SyncChannelEvents(store, new SingleEventTransport(evt), signer, clock);
        var report = await sync.RunAsync(ct);

        Assert.Equal(0, report.CoversApplied);
        Assert.Contains("cover-not-owner", report.Rejections);

        var cover = await store.LoadChannelCoverAsync(bootstrap.Identity.ChannelId, ct);
        Assert.Null(cover);
    }

    /// <summary>Хранилище устройства: отдельный файл базы на каждое устройство.</summary>
    private LiteDbLocalStore NewStore(string name)
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, name));
        _stores.Add(store);
        return store;
    }

    /// <summary>Подписанное событие обложки от указанного автора.</summary>
    private static async Task<SignedEvent> BuildCoverEventAsync(
        string channelId,
        string author,
        byte[] secretKey,
        byte[] publicKey,
        int epoch,
        IEd25519Signer signer,
        ILocalStore store,
        IClock clock,
        CancellationToken cancellationToken)
    {
        var attachment = new MediaAttachment(
            "cover",
            MediaKinds.Photo,
            MediaLimits.MimeWebP,
            10,
            10,
            0,
            100,
            null,
            null,
            null,
            Hashing.Sha256Hex([1, 2, 3]),
            null,
            null);

        var evt = new ChannelEvent
        {
            Type = EventTypes.ChannelCover,
            Channel = channelId,
            Author = author,
            Epoch = epoch,
            Lamport = await store.NextLamportAsync(channelId, cancellationToken).ConfigureAwait(false),
            Parents = [],
            CreatedAt = clock.UtcNow,
            Body = new JsonObject
            {
                ["media"] = new JsonArray(attachment.ToJson()),
            },
        };

        return EventSigning.Sign(evt, signer, secretKey, publicKey);
    }

    /// <summary>Обложка 20×20 для проверки.</summary>
    private static byte[] BuildCoverImage()
    {
        using var bitmap = new SKBitmap(20, 20, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(20, 90, 60));

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Транспорт, отдающий одно событие.</summary>
    private sealed class SingleEventTransport : ISyncTransport
    {
        private readonly SignedEvent _evt;
        private bool _sent;

        public SingleEventTransport(SignedEvent evt) => _evt = evt;

        public bool IsAvailable => true;

        public string Description => "Транспорт одного события";

        public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            if (_sent)
            {
                return Task.FromResult<IReadOnlyList<SignedEvent>>([]);
            }

            _sent = true;
            return Task.FromResult<IReadOnlyList<SignedEvent>>([_evt]);
        }
    }

    /// <summary>Сеть без пиров: раздача объявляется, но никто её не забирает.</summary>
    private sealed class FakeNetwork : INetworkSyncTransport
    {
        public bool IsAvailable => true;

        public string Description => "Тестовая сеть без пиров";

        public string PeerId => "fake-peer";

        public string ListenAddress => "fake";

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

        public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SignedEvent>>([]);

        public Task PublishMessageAsync(SyncMessage message, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<SyncMessage>> ReceiveMessagesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SyncMessage>>([]);

        public IDisposable SubscribeMessages(string kind, Action<SyncMessage> handler) => new NoopSubscription();

        public Task PublishSegmentAsync(SegmentPointer pointer, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishChannelHeadsAsync(ChannelHeads heads, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishManifestAsync(string channelId, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<string>> FindManifestProvidersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<byte[]?> DownloadManifestAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        public Task<IReadOnlyList<SegmentPointer>> FindSegmentPointersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SegmentPointer>>([]);

        public Task<byte[]?> DownloadSegmentAsync(string hash, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        private sealed class NoopSubscription : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
