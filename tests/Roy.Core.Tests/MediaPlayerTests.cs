using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Channels;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Медиа в ленте и встроенный плеер (AC-04, §5.7, §8.5): файл поста докачивается
/// у пиров по описанию раздачи из подписанного события, попадает в кэш и открывается
/// встроенным плеером. Внешний плеер не используется.
/// </summary>
public sealed class MediaPlayerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "media-" + Guid.NewGuid().ToString("N"));

    private readonly List<LibP2pSyncTransport> _transports = [];

    private readonly List<MonoTorrentSwarm> _swarms = [];

    private LiteDbLocalStore? _storeA;
    private LiteDbLocalStore? _storeB;
    private FileMediaCache? _cacheA;
    private FileMediaCache? _cacheB;

    public void Dispose()
    {
        foreach (var swarm in _swarms)
        {
            swarm.Dispose();
        }

        foreach (var transport in _transports)
        {
            transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _storeA?.Dispose();
        _storeB?.Dispose();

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
    public async Task Видео_докачанное_по_P2P_открывается_встроенным_плеером()
    {
        var ct = TestContext.Current.CancellationToken;
        var network = await CreateNetworkAsync(ct);

        // Ролик собирается на устройстве: VP9 в собственном контейнере WebM.
        var video = DemoVideoFactory.CreateSampleWebm(160, 90, 10);
        var attachment = BuildVideoAttachment(video);

        // Автор публикует пост с видео и объявляет раздачу в сети.
        var posted = await PublishVideoPostAsync(network, attachment, ct);
        await network.MediaA.ShareAsync(
            network.ChannelId,
            attachment.Metainfo!,
            video,
            ct,
            MediaKind.Video);

        // Подписчик получает подписанное событие поста.
        var received = await WaitForVideoPostAsync(network, posted, ct);
        Assert.NotNull(received);
        Assert.Equal(attachment.Metainfo!.Infohash, received!.Metainfo!.Infohash);

        // Файл докачивается у пиров: автор отдаёт запрошенные куски.
        var fetch = network.MediaB.FetchAttachmentAsync(network.ChannelId, received, ct);
        var deadline = DateTime.UtcNow.AddSeconds(60);

        while (!fetch.IsCompleted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200, ct);
        }

        var result = await fetch;
        Assert.True(result.Received, result.Error);
        Assert.Equal(video, result.Content);

        // Файл лежит в кэше по инфохэшу — именно по этому ключу его ищет плеер ленты.
        var path = network.CacheB.FilePath(attachment.Metainfo.Infohash);
        Assert.NotNull(path);
        Assert.Equal(video, await File.ReadAllBytesAsync(path!, ct));

        // Встроенный плеер открывает файл из кэша: кадр декодируется, длительность известна.
        var player = new WebmPlayer(new Vp9VideoDecoder(), network.Clock, new OpusAudioDecoder(), null);

        bool opened;
        using (var source = new FileMediaPlaybackSource(path!, attachment.Size))
        {
            opened = await player.OpenAsync(source, verified: true, ct);
        }

        Assert.True(opened, player.ErrorMessage);
        Assert.True(player.IsReady);
        Assert.True(player.DurationMs > 0);
    }

    [Fact]
    public async Task Файл_не_прошедший_проверку_по_хешу_не_попадает_в_кэш()
    {
        var ct = TestContext.Current.CancellationToken;
        var network = await CreateNetworkAsync(ct);

        var video = DemoVideoFactory.CreateSampleWebm(160, 90, 6);
        var attachment = BuildVideoAttachment(video);

        // Подпись события подменена: подписанный хеш не совпадает с файлом пира.
        var forged = attachment with { Sha256 = Hashing.Sha256Hex([1, 2, 3]) };

        var posted = await PublishVideoPostAsync(network, forged, ct);
        await network.MediaA.ShareAsync(
            network.ChannelId,
            forged.Metainfo!,
            video,
            ct,
            MediaKind.Video);

        var received = await WaitForVideoPostAsync(network, posted, ct);
        Assert.NotNull(received);

        var fetch = network.MediaB.FetchAttachmentAsync(network.ChannelId, received!, ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);

        while (!fetch.IsCompleted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200, ct);
        }

        var result = await fetch;
        Assert.False(result.Received);
        Assert.Null(network.CacheB.FilePath(forged.Metainfo!.Infohash));
    }

    /// <summary>Описание раздачи ролика: торрент v2 и подписанный хеш файла.</summary>
    private static MediaAttachment BuildVideoAttachment(byte[] video)
    {
        const int pieceLength = 64 * 1024;

        var torrent = TorrentMetainfoBuilder.Build("video-1.webm", [("video-1.webm", video)], pieceLength);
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
            video.LongLength,
            MediaCodecs.VideoVp9,
            MediaCodecs.AudioOpus,
            metainfo,
            Hashing.Sha256Hex(video),
            null,
            null);
    }

    /// <summary>Публикация поста с видео: подписанное событие уходит в сеть.</summary>
    private static async Task<SignedEvent> PublishVideoPostAsync(Network network, MediaAttachment attachment, CancellationToken cancellationToken)
    {
        var identity = await network.VaultA.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var manifest = await network.StoreA.LoadManifestAsync(network.ChannelId, cancellationToken).ConfigureAwait(false);
        Assert.NotNull(manifest);

        var evt = new ChannelEvent
        {
            Type = EventTypes.PostCreate,
            Channel = network.ChannelId,
            Author = identity.Fingerprint,
            Epoch = manifest!.Epoch,
            Lamport = await network.StoreA.NextLamportAsync(network.ChannelId, cancellationToken).ConfigureAwait(false),
            Parents = await network.StoreA.LoadChannelHeadsAsync(network.ChannelId, cancellationToken).ConfigureAwait(false),
            CreatedAt = network.Clock.UtcNow,
            Body = new System.Text.Json.Nodes.JsonObject
            {
                ["text"] = "Ролик из сети",
                ["allowComments"] = true,
                ["media"] = new System.Text.Json.Nodes.JsonArray(attachment.ToJson()),
            },
        };

        var signed = EventSigning.Sign(
            evt,
            network.Signer,
            identity.Keys.Ed25519SecretKey,
            identity.Keys.Ed25519PublicKey);

        await network.StoreA.SaveEventAsync(signed, network.Clock.MonotonicUtcNow, cancellationToken).ConfigureAwait(false);
        await network.TransportA.PublishAsync(signed, cancellationToken).ConfigureAwait(false);
        return signed;
    }

    /// <summary>
    /// Ожидание поста с видео у подписчика. Автор повторяет публикацию: gossip
    /// не хранит сообщения для ещё не подключённых пиров (§8.2).
    /// </summary>
    private static async Task<MediaAttachment?> WaitForVideoPostAsync(
        Network network,
        SignedEvent posted,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        var published = DateTime.UtcNow.AddSeconds(-2);

        while (DateTime.UtcNow < deadline)
        {
            // События приходят из сети только через цикл синхронизации (§8.2).
            await network.SyncB.RunAsync(cancellationToken).ConfigureAwait(false);

            foreach (var stored in await network.StoreB.LoadEventsAsync(network.ChannelId, cancellationToken).ConfigureAwait(false))
            {
                if (!string.Equals(stored.Event.Payload["type"]?.GetValue<string>(), EventTypes.PostCreate, StringComparison.Ordinal))
                {
                    continue;
                }

                var attachments = MediaAttachment.FromEvent(stored.Event.Payload);
                var video = attachments.FirstOrDefault(a => string.Equals(a.Kind, MediaKinds.Video, StringComparison.Ordinal));

                if (video is not null)
                {
                    return video;
                }
            }

            // Повторная публикация: сообщение могло уйти до появления пира в сети.
            if (DateTime.UtcNow >= published)
            {
                await network.TransportA.PublishAsync(posted, cancellationToken).ConfigureAwait(false);
                published = DateTime.UtcNow.AddSeconds(2);
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<Network> CreateNetworkAsync(CancellationToken cancellationToken)
    {
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        var storeA = new LiteDbLocalStore(Path.Combine(_root, "a.db"));
        var storeB = new LiteDbLocalStore(Path.Combine(_root, "b.db"));
        _storeA = storeA;
        _storeB = storeB;

        var cacheA = new FileMediaCache(Path.Combine(_root, "cache-a"), clock);
        var cacheB = new FileMediaCache(Path.Combine(_root, "cache-b"), clock);
        _cacheA = cacheA;
        _cacheB = cacheB;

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

        // Два роя раздачи: узлы теста не должны мешать друг другу (§4.2).
        var swarmA = new MonoTorrentSwarm(Path.Combine(_root, "swarm-a"), "127.0.0.1");
        var swarmB = new MonoTorrentSwarm(Path.Combine(_root, "swarm-b"), "127.0.0.1");
        _swarms.Add(swarmA);
        _swarms.Add(swarmB);

        var mediaA = new MediaExchange(cacheA, transportA, swarmA);
        var mediaB = new MediaExchange(cacheB, transportB, swarmB);

        // Синхронизация подписчика: без неё события из сети не забираются.
        var syncB = new SyncChannelEvents(storeB, transportB, signer, clock, transportB);

        return new Network(storeA, storeB, cacheA, cacheB, vaultA, signer, clock, transportA, transportB, mediaA, mediaB, syncB, channelId);
    }

    private sealed record Network(
        LiteDbLocalStore StoreA,
        LiteDbLocalStore StoreB,
        FileMediaCache CacheA,
        FileMediaCache CacheB,
        SodiumIdentityVault VaultA,
        SodiumEd25519Signer Signer,
        SystemClock Clock,
        LibP2pSyncTransport TransportA,
        LibP2pSyncTransport TransportB,
        MediaExchange MediaA,
        MediaExchange MediaB,
        SyncChannelEvents SyncB,
        string ChannelId);
}
