using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Приостановка передач по условиям сети и питания (MD-06, MD-03, ST-03):
/// переключатели «Только по Wi‑Fi», «Раздавать на зарядке» и «Скачивать
/// автоматически» должны действительно останавливать передачи, а не только
/// показываться в интерфейсе.
/// </summary>
public sealed class TransferPolicyTests : IDisposable
{
    private const long Gib = 1024L * 1024L * 1024L;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "transfer-" + Guid.NewGuid().ToString("N"));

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
    public async Task Файл_не_скачивается_на_тарифицируемой_сети()
    {
        var ct = TestContext.Current.CancellationToken;
        var (policy, network, exchange, cache, _) = await CreateAsync(unmetered: false, onAcPower: true, ct);

        await policy.SetUnmeteredOnlyAsync(true, ct);

        var attachment = BuildAttachment();
        var result = await exchange.FetchAttachmentAsync("chan:test", attachment, ct);

        Assert.False(result.Received);
        Assert.NotNull(result.Error);
        Assert.Contains("сеть", result.Error!, StringComparison.OrdinalIgnoreCase);

        // Ни один кусок не запрошен: трафик не расходуется.
        Assert.DoesNotContain(network.Published, message => message.Kind == SyncMessageKinds.Media);
        Assert.Null(cache.FilePath(attachment.Metainfo!.Infohash));
    }

    [Fact]
    public async Task Раздача_не_объявляется_при_приостановленных_передачах()
    {
        var ct = TestContext.Current.CancellationToken;
        var (policy, network, exchange, _, swarm) = await CreateAsync(unmetered: true, onAcPower: false, ct);

        await policy.SetSeedOnChargingAsync(true, ct);

        var content = new byte[] { 1, 2, 3, 4 };
        var metainfo = MediaShareDescription.Describe(content, "media-1");

        await exchange.ShareAsync("chan:test", metainfo, content, ct);

        // Файл сохранён локально, но в раздачу не встал и в сеть не объявлен.
        Assert.Equal(0, swarm.Seeds);
        Assert.DoesNotContain(network.Published, message => message.Kind == SyncMessageKinds.Media);
    }

    [Fact]
    public async Task Файл_не_встаёт_в_раздачу_при_приостановленных_передачах()
    {
        var ct = TestContext.Current.CancellationToken;
        var (policy, network, exchange, cache, swarm) = await CreateAsync(unmetered: false, onAcPower: true, ct);

        await policy.SetUnmeteredOnlyAsync(true, ct);

        var content = new byte[] { 9, 8, 7 };
        var metainfo = MediaShareDescription.Describe(content, "media-1");

        await exchange.ShareAsync("chan:test", metainfo, content, ct);

        // Файл лежит в кэше, но пиры о нём не узнают: ни раздачи, ни объявления.
        Assert.Equal(0, swarm.Seeds);
        Assert.NotNull(cache.FilePath(metainfo.Infohash));
        Assert.DoesNotContain(network.Published, message => message.Kind == SyncMessageKinds.Media);
    }

    [Fact]
    public async Task Передачи_идут_когда_условия_разрешают()
    {
        var ct = TestContext.Current.CancellationToken;
        var (policy, network, exchange, cache, swarm) = await CreateAsync(unmetered: true, onAcPower: true, ct);

        await policy.SetUnmeteredOnlyAsync(true, ct);
        await policy.SetSeedOnChargingAsync(true, ct);

        var content = new byte[] { 1, 2, 3, 4 };
        var metainfo = MediaShareDescription.Describe(content, "media-1");

        await exchange.ShareAsync("chan:test", metainfo, content, ct);

        // Раздача объявлена в сети: файл доступен пирам.
        Assert.Equal(1, swarm.Seeds);
        Assert.Contains(network.Published, message => message.Kind == SyncMessageKinds.Media);
        Assert.NotNull(cache.FilePath(metainfo.Infohash));
    }

    [Fact]
    public async Task Автозагрузка_выключена_значит_файл_не_качается_в_фоне()
    {
        var ct = TestContext.Current.CancellationToken;
        var (policy, network, exchange, cache, _) = await CreateAsync(unmetered: true, onAcPower: true, ct);

        await policy.SetAutoDownloadAsync(false, ct);

        var attachment = BuildAttachment();
        var evt = await BuildPostEventAsync(attachment, ct);

        var sync = new SyncChannelEvents(NewStore("sync.db"), new EventTransport(evt), new SodiumEd25519Signer(), new SystemClock(), null, null, null, exchange, policy);
        await sync.RunAsync(ct);

        // Фоновая докачка не запускается: файл появится только по запросу пользователя.
        await Task.Delay(500, ct);

        Assert.Null(cache.FilePath(attachment.Metainfo!.Infohash));
    }

    /// <summary>Хранилище, кэш, политика и обмен медиа с записывающей сетью.</summary>
    private async Task<(MediaPolicyEngine Policy, RecordingNetwork Network, MediaExchange Exchange, FileMediaCache Cache, FakeTorrentSwarm Swarm)>
        CreateAsync(bool unmetered, bool onAcPower, CancellationToken cancellationToken)
    {
        var store = NewStore("main.db");
        var cache = new FileMediaCache(Path.Combine(_root, "cache"), new SystemClock());
        var swarm = new FakeTorrentSwarm();
        var policy = new MediaPolicyEngine(
            cache,
            store,
            new FakeStorage(),
            new FakeNetwork(unmetered),
            new FakePower(onAcPower),
            swarm);

        var network = new RecordingNetwork();
        var exchange = new MediaExchange(cache, network, swarm, policy);

        await Task.CompletedTask;
        return (policy, network, exchange, cache, swarm);
    }

    /// <summary>Хранилище устройства: отдельный файл базы на каждое устройство.</summary>
    private LiteDbLocalStore NewStore(string name)
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, name));
        _stores.Add(store);
        return store;
    }

    /// <summary>Описание раздачи видео: инфохэш и подписанный хеш файла.</summary>
    private static MediaAttachment BuildAttachment()
    {
        const int pieceLength = 64 * 1024;
        var content = new byte[128];
        Array.Fill(content, (byte)7);

        var torrent = TorrentMetainfoBuilder.Build("video-1.webm", [("video-1.webm", content)], pieceLength);
        var metainfo = new TorrentMetainfo(
            ProtocolVersion.Current,
            torrent.Name,
            torrent.Infohash,
            torrent.PieceLength,
            torrent.RootHash,
            torrent.Files.Select(f => new TorrentFileEntry(
                f.Name,
                f.Size,
                Convert.ToHexString(f.PiecesRoot).ToLowerInvariant(),
                Convert.ToBase64String(f.Pieces.SelectMany(p => p).ToArray()))).ToArray());

        return new MediaAttachment(
            "video-1",
            MediaKinds.Video,
            "video/webm",
            160,
            90,
            1000,
            content.LongLength,
            MediaCodecs.VideoVp9,
            MediaCodecs.AudioOpus,
            metainfo,
            Hashing.Sha256Hex(content),
            null,
            null);
    }

    /// <summary>Подписанное событие поста с видеовложением.</summary>
    private static async Task<SignedEvent> BuildPostEventAsync(MediaAttachment attachment, CancellationToken cancellationToken)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "test-data", "transfer-post");
        Directory.CreateDirectory(root);

        var store = new LiteDbLocalStore(Path.Combine(root, "post.db"));
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(cancellationToken);

        var evt = new ChannelEvent
        {
            Type = EventTypes.PostCreate,
            Channel = bootstrap.Identity.ChannelId,
            Author = bootstrap.Identity.Fingerprint,
            Epoch = bootstrap.Manifest.Epoch,
            Lamport = await store.NextLamportAsync(bootstrap.Identity.ChannelId, cancellationToken).ConfigureAwait(false),
            Parents = [],
            CreatedAt = clock.UtcNow,
            Body = new JsonObject
            {
                ["text"] = "Ролик",
                ["allowComments"] = true,
                ["media"] = new JsonArray(attachment.ToJson()),
            },
        };

        var signed = EventSigning.Sign(evt, signer, bootstrap.Identity.Keys.Ed25519SecretKey, bootstrap.Identity.Keys.Ed25519PublicKey);
        store.Dispose();
        return signed;
    }

    private sealed class FakeStorage : IDeviceStorage
    {
        public long TotalBytes => 64 * Gib;

        public long FreeBytes => 32 * Gib;
    }

    private sealed class FakeNetwork(bool unmetered) : INetworkConditions
    {
        public bool IsConnected => true;

        public bool IsUnmetered => unmetered;
    }

    private sealed class FakePower(bool onAcPower) : IPowerConditions
    {
        public bool IsOnAcPower => onAcPower;
    }

    /// <summary>Сеть без пиров: сообщения записываются, входящие — выдаются по списку.</summary>
    private sealed class RecordingNetwork : INetworkSyncTransport
    {
        private readonly Queue<SyncMessage> _inbox = new();

        public List<SyncMessage> Published { get; } = [];

        public void Deliver(SyncMessage message) => _inbox.Enqueue(message);

        public bool IsAvailable => true;

        public string Description => "Записывающая сеть";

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

    /// <summary>Транспорт, отдающий одно событие.</summary>
    private sealed class EventTransport(SignedEvent evt) : ISyncTransport
    {
        private bool _sent;

        public bool IsAvailable => true;

        public string Description => "Транспорт одного события";

        public Task PublishAsync(SignedEvent sent, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            if (_sent)
            {
                return Task.FromResult<IReadOnlyList<SignedEvent>>([]);
            }

            _sent = true;
            return Task.FromResult<IReadOnlyList<SignedEvent>>([evt]);
        }
    }
}
