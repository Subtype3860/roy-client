using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Storage;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Хранение медиа в кэше (§5.7, MD-05): собранный файл заменяет куски
/// раздачи, поэтому занятое место считается один раз, а кусок для пира
/// вырезается из файла.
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
        var exchange = new MediaExchange(cache, new FakeTransport());
        var content = BuildContent(200_000);

        var offer = await exchange.ShareAsync("chan:test", "media-1", content, PieceLength, ct);

        // Занятое место — размер файла, а не файла вместе с кусками (MD-05).
        Assert.Equal(content.Length, cache.UsedBytes);
        Assert.Equal(content.Length, offer.Size);

        // Отдельных кусков на диске нет: файл заменяет их.
        Assert.False(Directory.Exists(Path.Combine(_root, "cache", "media", "media-1", "pieces")));

        // Кусок для пира вырезается из файла: раздача продолжается.
        Assert.Equal(content.AsSpan(0, PieceLength).ToArray(), cache.LoadPiece("media-1", 0));

        var last = (content.Length - 1) / PieceLength;
        Assert.Equal(
            content.AsSpan(last * PieceLength).ToArray(),
            cache.LoadPiece("media-1", last));
    }

    [Fact]
    public void Кусок_вырезается_из_собранного_файла()
    {
        var cache = new FileMediaCache(Path.Combine(_root, "cache-slice"));
        cache.SaveFile("media-2", BuildContent(1000));
        cache.Track("media-2", MediaKind.Photo, 1000, 1000, "chan:test", 400);

        Assert.Equal(400, cache.LoadPiece("media-2", 0)!.Length);
        Assert.Equal(400, cache.LoadPiece("media-2", 1)!.Length);
        Assert.Equal(200, cache.LoadPiece("media-2", 2)!.Length);
        Assert.Null(cache.LoadPiece("media-2", 3));
    }

    [Fact]
    public void Удалённый_кусок_удаляет_и_собранный_файл()
    {
        var cache = new FileMediaCache(Path.Combine(_root, "cache-broken"));
        cache.SaveFile("media-3", BuildContent(1000));
        cache.Track("media-3", MediaKind.Photo, 1000, 1000, "chan:test", 400);

        cache.RemovePiece("media-3", 0);

        // Собранный файл содержит этот кусок: он больше не годится (AC-14).
        Assert.Null(cache.FilePath("media-3"));
        Assert.Null(cache.LoadPiece("media-3", 0));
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

        var exchange = new MediaExchange(cache, new FakeTransport(), policy);

        // Ролик на 600 байт занимает 600, а не 1200: файла в кэше одна копия.
        await exchange.ShareAsync("chan:test", "video-1", BuildContent(600), PieceLength, ct, MediaKind.Video);
        Assert.Equal(600, cache.UsedBytes);

        // Следующий файл переполняет кэш: ролик вытесняется раньше фото (MD-05).
        await exchange.ShareAsync("chan:test", "photo-1", BuildContent(600), PieceLength, ct, MediaKind.Photo);

        Assert.True(cache.UsedBytes <= 1000, $"Занято {cache.UsedBytes} при лимите 1000.");
        Assert.Null(cache.LoadPiece("video-1", 0));
        Assert.NotNull(cache.LoadPiece("photo-1", 0));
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
