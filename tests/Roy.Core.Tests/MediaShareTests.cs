using System.Text.Json.Nodes;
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
using SkiaSharp;

namespace Roy.Core.Tests;

/// <summary>
/// Раздача медиаобъектов по торрент-рою (§5.7, §8.5, AC-03): публикация поста с фото
/// или видео, объявление раздачи в сети libp2p и приём файла из роя BitTorrent v2.
/// Байты идут протоколом торрента, а по топику передаётся только объявление (§4.2).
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

    private readonly List<MonoTorrentSwarm> _swarms = [];

    private LiteDbLocalStore? _storeA;

    private LiteDbLocalStore? _storeB;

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
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Узел_получает_фото_по_рою_и_проверяет_хеши()
    {
        var ct = TestContext.Current.CancellationToken;

        var eventsA = await NewTransport();
        var eventsB = await NewTransport();
        var mediaA = await NewTransport();
        var mediaB = await NewTransport();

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
        var shareA = new MediaExchange(cacheA, mediaA, NewSwarm("swarm-a"));
        var shareB = new MediaExchange(cacheB, mediaB, NewSwarm("swarm-b"));

        // Публикация фото: конвертация в WebP, хеши и описание раздачи в событии.
        var publish = new PublishMediaPost(storeA, vaultA, signer, clock, new SkiaMediaPipeline());
        var source = CreatePng(1600, 1200);
        var published = await publish.RunAsync("Новость с фотографией", [source], ct, PieceLength);
        Assert.True(published.Published, published.Error);

        var attachment = published.Attachments![0];

        // Отправитель ставит фото в раздачу роя и объявляет раздачу в сети.
        var photo = await ConvertAsync(new SkiaMediaPipeline(), source);
        var metainfo = MediaShareDescription.Describe(photo, "photo-1.webp", PieceLength);
        var offer = await shareA.ShareAsync(channelId, metainfo, photo, ct);

        Assert.Equal(attachment.Sha256, offer.Sha256);
        Assert.Equal(metainfo.Infohash, offer.Infohash);

        // В объявлении — адрес пира роя: по нему файл и забирают (docs/PROTOCOL.md).
        Assert.False(string.IsNullOrEmpty(offer.SwarmAddress));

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

        // Второй узел берёт файл из роя по описанию раздачи из подписанного события.
        var item = received!["media"]!.AsArray()[0]!.AsObject();
        var signed = TorrentMetainfo.FromJson(item["metainfo"] as JsonObject);
        Assert.NotNull(signed);
        Assert.Equal(metainfo.Infohash, signed!.Infohash);

        var fetched = await shareB.FetchAsync(channelId, signed, attachment.Sha256, ct);

        Assert.True(fetched.Received, fetched.Error);
        Assert.NotNull(fetched.Content);

        // Собранный файл совпадает с исходным и проходит валидацию (§5.8).
        Assert.Equal(attachment.Sha256, Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(fetched.Content!)).ToLowerInvariant());

        var validation = MediaValidator.ValidatePhoto(fetched.Content!);
        Assert.True(validation.Accepted, validation.Error);
        Assert.Empty(validation.NotesList);
    }

    [Fact]
    public async Task Узел_получает_видео_по_рою()
    {
        var ct = TestContext.Current.CancellationToken;

        var mediaA = await NewTransport();
        var mediaB = await NewTransport();
        mediaA.SubscribeChannel("chan:video");
        mediaB.SubscribeChannel("chan:video");
        mediaB.AddPeer(mediaA.ListenAddress);
        mediaA.AddPeer(mediaB.ListenAddress);

        var cacheA = new FileMediaCache(Path.Combine(_root, "cache-video-a"));
        var cacheB = new FileMediaCache(Path.Combine(_root, "cache-video-b"));
        var shareA = new MediaExchange(cacheA, mediaA, NewSwarm("swarm-video-a"));
        var shareB = new MediaExchange(cacheB, mediaB, NewSwarm("swarm-video-b"));

        // Ролик в собственном контейнере WebM: так он идёт по сети (§5.7).
        var video = DemoVideoFactory.CreateSampleWebm(160, 90, 10);
        var metainfo = MediaShareDescription.Describe(video, "video-1.webm", PieceLength);

        var offer = await shareA.ShareAsync("chan:video", metainfo, video, ct, MediaKind.Video);
        Assert.Equal(metainfo.Infohash, offer.Infohash);

        var fetched = await shareB.FetchAsync("chan:video", metainfo, offer.Sha256, ct, MediaKind.Video);

        Assert.True(fetched.Received, fetched.Error);
        Assert.Equal(video, fetched.Content);

        // Файл в кэше читателя совпадает с принятым.
        Assert.Equal(video, cacheB.LoadFile(metainfo.Infohash));
    }

    [Fact]
    public async Task Читатель_запрашивает_объявление_у_автора_раздачи()
    {
        var ct = TestContext.Current.CancellationToken;

        var mediaA = await NewTransport();
        var mediaB = await NewTransport();
        mediaA.SubscribeChannel("chan:need");
        mediaB.SubscribeChannel("chan:need");
        mediaB.AddPeer(mediaA.ListenAddress);
        mediaA.AddPeer(mediaB.ListenAddress);

        var cacheA = new FileMediaCache(Path.Combine(_root, "cache-need-a"));
        var cacheB = new FileMediaCache(Path.Combine(_root, "cache-need-b"));
        var shareA = new MediaExchange(cacheA, mediaA, NewSwarm("swarm-need-a"));
        var shareB = new MediaExchange(cacheB, mediaB, NewSwarm("swarm-need-b"));

        var video = DemoVideoFactory.CreateSampleWebm(160, 90, 10);
        var metainfo = MediaShareDescription.Describe(video, "video-1.webm", PieceLength);
        var offer = await shareA.ShareAsync("chan:need", metainfo, video, ct, MediaKind.Video);
        Assert.False(string.IsNullOrEmpty(offer.SwarmAddress));

        // Ответ автора на запрос объявления: в нём адрес пира роя.
        var announced = new TaskCompletionSource<MediaOffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        mediaB.SubscribeMessages(SyncMessageKinds.Media, message =>
        {
            var parsed = MediaOffer.FromJson(message.Payload);
            if (parsed is not null &&
                string.Equals(parsed.Infohash, metainfo.Infohash, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(parsed.SwarmAddress))
            {
                announced.TrySetResult(parsed);
            }
        });

        // Запрос объявления: читатель знает инфохэш файла, но не знает адрес пира.
        var body = new MediaNeed(metainfo.Infohash).ToJson();
        body["action"] = MediaMessageKinds.Need;

        // Запрос повторяется, пока ответ не пришёл: первая публикация может уйти
        // в пустоту, пока сеть топика ещё не собралась (docs/PROTOCOL.md).
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && !announced.Task.IsCompleted)
        {
            await mediaB.PublishMessageAsync(new SyncMessage(SyncMessageKinds.Media, "chan:need", body), ct);
            await Task.WhenAny(announced.Task, Task.Delay(TimeSpan.FromMilliseconds(500), ct));
        }

        Assert.True(announced.Task.IsCompleted, "Автор раздачи не ответил на запрос объявления.");
        var answer = await announced.Task;
        Assert.Equal(offer.SwarmAddress, answer.SwarmAddress);

        // Файл берётся из роя по объявлению, полученному в ответ на запрос.
        var fetched = await shareB.FetchAsync("chan:need", metainfo, offer.Sha256, ct, MediaKind.Video);
        Assert.True(fetched.Received, fetched.Error);
        Assert.Equal(video, fetched.Content);
    }

    private async Task<LibP2pSyncTransport> NewTransport()
    {
        var transport = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.Add(transport);
        await transport.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        return transport;
    }

    private MonoTorrentSwarm NewSwarm(string name)
    {
        var swarm = new MonoTorrentSwarm(Path.Combine(_root, name), "127.0.0.1");
        _swarms.Add(swarm);
        return swarm;
    }

    private static async Task<byte[]> ConvertAsync(
        SkiaMediaPipeline pipeline,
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
