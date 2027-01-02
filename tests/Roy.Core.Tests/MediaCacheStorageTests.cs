using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Storage;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Хранение медиа в кэше (§5.7, MD-05): в кэше лежит собранный проверенный файл,
/// а куски раздачи хранит рой BitTorrent. Занятое место считается один раз.
/// </summary>
public sealed class MediaCacheStorageTests : IDisposable
{
    private const int PieceLength = 16 * 1024;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "storage-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Раздача_хранит_файл_одной_копией()
    {
        var ct = TestContext.Current.CancellationToken;
        var cache = new FileMediaCache(Path.Combine(_root, "cache"));
        var exchange = new MediaExchange(cache, new FakeTransport(), new FakeTorrentSwarm());
        var content = BuildContent(200_000);
        var metainfo = MediaShareDescription.Describe(content, "media-1.webp", PieceLength);

        var offer = await exchange.ShareAsync("chan:test", metainfo, content, ct);

        // Занятое место — размер файла, а не файла вместе с кусками (MD-05).
        Assert.Equal(content.Length, cache.UsedBytes);
        Assert.Equal(content.Length, offer.Size);

        // Отдельных кусков на диске нет: файл хранится целиком.
        Assert.False(Directory.Exists(Path.Combine(_root, "cache", "media", metainfo.Infohash, "pieces")));

        // Файл в кэше цел и совпадает с раздачей.
        Assert.Equal(content, cache.LoadFile(metainfo.Infohash));
    }

    [Fact]
    public void Удалённый_файл_освобождает_место()
    {
        var cache = new FileMediaCache(Path.Combine(_root, "cache-removed"));
        cache.SaveFile("media-3", BuildContent(1000));
        cache.Track("media-3", MediaKind.Photo, 1000, 1000, "chan:test", PieceLength);

        Assert.Equal(1000, cache.UsedBytes);

        cache.Remove("media-3");

        // Файла нет — освободилось место под следующий (MD-05, MD-12).
        Assert.Equal(0, cache.UsedBytes);
        Assert.Null(cache.FilePath("media-3"));
    }

    [Fact]
    public async Task Квота_видит_файл_одной_копией()
    {
        var ct = TestContext.Current.CancellationToken;
        var cache = new FileMediaCache(Path.Combine(_root, "cache-quota"));
        using var store = new LiteDbLocalStore(Path.Combine(_root, "quota.db"));
        var policy = new MediaPolicyEngine(
            cache,
            store,
            new FakeStorage(),
            new FakeNetwork(),
            new FakePower());

        await policy.SetLimitAsync(1000, ct);
        await policy.SetUnmeteredOnlyAsync(false, ct);
        await policy.SetSeedOnChargingAsync(false, ct);

        var exchange = new MediaExchange(cache, new FakeTransport(), new FakeTorrentSwarm(), policy);

        // Ролик на 600 байт занимает 600, а не 1200: файла в кэше одна копия.
        var video = BuildContent(600);
        var videoMetainfo = MediaShareDescription.Describe(video, "video-1.webm", PieceLength);
        await exchange.ShareAsync("chan:test", videoMetainfo, video, ct, MediaKind.Video);
        Assert.Equal(600, cache.UsedBytes);

        // Следующий файл переполняет кэш: ролик вытесняется раньше фото (MD-05).
        var photo = BuildContent(600);
        var photoMetainfo = MediaShareDescription.Describe(photo, "photo-1.webp", PieceLength);
        await exchange.ShareAsync("chan:test", photoMetainfo, photo, ct, MediaKind.Photo);

        Assert.True(cache.UsedBytes <= 1000, $"Занято {cache.UsedBytes} при лимите 1000.");
        Assert.Null(cache.FilePath(videoMetainfo.Infohash));
        Assert.NotNull(cache.FilePath(photoMetainfo.Infohash));
    }

    /// <summary>Содержимое файла: детерминированные байты, отличающиеся от нулей.</summary>
    private static byte[] BuildContent(int length)
    {
        var content = new byte[length];
        for (var index = 0; index < length; index++)
        {
            content[index] = (byte)((index * 31 + (index >> 8)) & 0xFF);
        }

        return content;
    }

    private sealed class FakeStorage : IDeviceStorage
    {
        public long TotalBytes => 64L * 1024 * 1024 * 1024;

        public long FreeBytes => 32L * 1024 * 1024 * 1024;
    }

    private sealed class FakeNetwork : INetworkConditions
    {
        public bool IsConnected => true;

        public bool IsUnmetered => true;
    }

    private sealed class FakePower : IPowerConditions
    {
        public bool IsOnAcPower => true;
    }

    /// <summary>Сеть без пиров: сообщения только записываются.</summary>
    private sealed class FakeTransport : INetworkSyncTransport
    {
        private readonly Queue<SyncMessage> _inbox = new();

        public bool IsAvailable => true;

        public string Description => "Сеть проверки кэша";

        public string PeerId => "cache-peer";

        public string ListenAddress => "cache";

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
            _inbox.Enqueue(message);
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

        public Task<byte[]?> DownloadSegmentAsync(string hash, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        public Task<IReadOnlyList<SegmentPointer>> FindSegmentPointersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SegmentPointer>>([]);

        private sealed class NoopSubscription : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
