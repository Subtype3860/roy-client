using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Публикация видео в ленту (§5.7, MD-02, MD-15, ME-04): исходник всегда
/// перекодируется в WebM — VP9 и Opus, до 1080p и 30 fps, не длиннее 180 секунд.
/// Готовый файл раздаётся по P2P, в событии — описание раздачи.
/// </summary>
public sealed class VideoPublishTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "video-" + Guid.NewGuid().ToString("N"));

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
                // Файл может быть ещё открыт: временный каталог теста не мешает.
            }
        }
    }

    [Fact]
    public void Видео_конвертируется_в_WebM_VP9()
    {
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);

        using var pipeline = new WebmVideoPipeline();
        var result = pipeline.ConvertVideo(source);

        Assert.True(result.Converted, result.Error);
        Assert.NotNull(result.Content);
        Assert.True(result.Content!.Length > 0);
        Assert.Equal(160, result.Width);
        Assert.Equal(90, result.Height);

        // Результат проходит проверку по профилю публикации (§5.8).
        var validation = MediaValidator.ValidateVideo(result.Content);
        Assert.True(validation.Accepted, validation.Error);
        Assert.Equal(MediaCodecs.VideoVp9, validation.VideoCodec);
    }

    [Fact]
    public void Конвертация_сохраняет_все_кадры_исходника()
    {
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);

        using var pipeline = new WebmVideoPipeline();
        var result = pipeline.ConvertVideo(source);

        Assert.True(result.Converted, result.Error);

        var timeline = ReadTimeline(result.Content!);
        var frames = timeline.FramesOf(timeline.VideoTrack!.Number);

        // Ни один кадр не теряется: 30 fps — предел частоты, а не фильтр кадров.
        Assert.Equal(10, frames.Count);
        Assert.Equal(0, frames[0].TimeMs);
    }

    [Fact]
    public void Ролик_60_кадров_в_секунду_приводится_к_30()
    {
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 60, 60);

        using var pipeline = new WebmVideoPipeline();
        var result = pipeline.ConvertVideo(source);

        Assert.True(result.Converted, result.Error);

        var timeline = ReadTimeline(result.Content!);
        var frames = timeline.FramesOf(timeline.VideoTrack!.Number);

        // Половина кадров отбрасывается: частота публикации — 30 fps (§5.7).
        Assert.Equal(30, frames.Count);

        var validation = MediaValidator.ValidateVideo(result.Content!);
        Assert.True(validation.Accepted, validation.Error);
    }

    [Fact]
    public void Длинный_ролик_публикуется_только_после_обрезки()
    {
        // Ролик длиннее трёх минут: метки времени через 20 секунд.
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 11, 30, 20_000);

        using var pipeline = new WebmVideoPipeline();

        // Без обрезки публикация не продолжается (MD-17).
        var whole = pipeline.ConvertVideo(source);
        Assert.False(whole.Converted);
        Assert.NotNull(whole.Error);
        Assert.Contains("180", whole.Error!, StringComparison.Ordinal);

        // С обрезкой ролик публикуется: берём первые 60 секунд.
        var trimmed = pipeline.ConvertVideo(source, new VideoEdit(0, 60_000, false));
        Assert.True(trimmed.Converted, trimmed.Error);
        Assert.InRange(trimmed.DurationMs, 1, 60_000);
    }

    [Fact]
    public void Кадры_и_звук_идут_по_времени_в_контейнере()
    {
        var writer = new WebmWriter(160, 90, 30);
        writer.WriteVideoFrame([1, 2, 3], 0, isKeyFrame: true);
        writer.WriteVideoFrame([4, 5, 6], 1000, isKeyFrame: false);
        writer.WriteAudioPacket([7, 8], 500);

        var timeline = ReadTimeline(writer.ToArray());

        // Звук и видео идут по времени: пакет звука стоит между кадрами.
        var times = timeline.Frames.Select(frame => frame.TimeMs).ToList();
        Assert.Equal(times.OrderBy(time => time).ToList(), times);
        Assert.Equal(3, timeline.Frames.Count);
        Assert.NotNull(timeline.AudioTrack);
        Assert.Equal(MediaCodecs.AudioOpus, timeline.AudioTrack!.Codec);
    }

    [Fact]
    public void Видео_длиннее_трёх_минут_не_публикуется_без_согласия()
    {
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);

        using var pipeline = new WebmVideoPipeline();

        // Пользователь выбрал отрезок длиннее трёх минут: публикация не продолжается (MD-17).
        var result = pipeline.ConvertVideo(source, new VideoEdit(0, 200_000, false));

        Assert.False(result.Converted);
        Assert.NotNull(result.Error);
        Assert.Contains("180", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Чужой_формат_исходника_отклоняется_понятно()
    {
        using var pipeline = new WebmVideoPipeline();

        // Не WebM: пользователю объясняется причина, а не приводится ошибка разбора.
        var result = pipeline.ConvertVideo([1, 2, 3, 4, 5, 6, 7, 8]);

        Assert.False(result.Converted);
        Assert.NotNull(result.Error);
        Assert.Contains("WebM", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Видео_публикуется_в_ленту_и_раздаётся_по_P2P()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, publish) = await CreatePublisherAsync(ct);

        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);
        var result = await publish.RunAsync(
            "Новость с роликом",
            [new MediaSource(source, VideoEdit.None)],
            ct);

        Assert.True(result.Published, result.Error);

        var attachment = result.Attachments![0];
        Assert.Equal(MediaKinds.Video, attachment.Kind);
        Assert.Equal(MediaLimits.MimeWebM, attachment.Mime);
        Assert.Equal(MediaCodecs.VideoVp9, attachment.VideoCodec);
        Assert.True(attachment.DurationMs > 0);
        Assert.Equal(160, attachment.Width);
        Assert.Equal(90, attachment.Height);
        Assert.False(string.IsNullOrEmpty(attachment.Metainfo?.Infohash));
        Assert.False(string.IsNullOrEmpty(attachment.Sha256));

        // В ленте видно видео: файл приходит по P2P, а в событии — описание раздачи.
        var feed = await new ReadFeed(store).RunAsync(null, ct);
        var post = Assert.Single(feed);
        Assert.NotNull(post.Media);
        Assert.Equal(MediaKinds.Video, post.Media![0].Kind);
    }

    [Fact]
    public async Task Видео_длиннее_трёх_минут_не_публикуется()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, publish) = await CreatePublisherAsync(ct);

        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);
        var result = await publish.RunAsync(
            "Новость с длинным роликом",
            [new MediaSource(source, new VideoEdit(0, 200_000, false))],
            ct);

        Assert.False(result.Published);
        Assert.NotNull(result.Error);
        Assert.Contains("180", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Сконвертированное_видео_открывается_встроенным_плеером()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);

        using var pipeline = new WebmVideoPipeline();
        var result = pipeline.ConvertVideo(source);
        Assert.True(result.Converted, result.Error);

        // Встроенный плеер открывает готовый файл: кадр декодируется (PL-01).
        var player = new WebmPlayer(new Vp9VideoDecoder(), new SystemClock());
        var frames = new List<DecodedVideoFrame>();
        player.FrameReady += (_, frame) => frames.Add(frame);

        Assert.True(await player.OpenAsync(new MemorySource(result.Content!), verified: true, ct));

        player.Play();
        await player.AdvanceAsync(ct);

        var frame = Assert.Single(frames);
        Assert.Equal(160, frame.Width);
        Assert.Equal(90, frame.Height);

        // Кадр не чёрный: цвет исходника дошёл через конвертацию (VP9 меняет значения).
        // Порядок байтов BGRA: синий, зелёный, красный, альфа.
        Assert.InRange(frame.Bgra[0], 25, 60);
        Assert.InRange(frame.Bgra[1], 70, 110);
        Assert.InRange(frame.Bgra[2], 180, 220);
        Assert.Equal(255, frame.Bgra[3]);
    }

    /// <summary>Дорожки и кадры готового файла: свой разбор контейнера.</summary>
    private static WebmTimeline ReadTimeline(byte[] content)
    {
        var demuxer = new WebmDemuxer();
        Assert.True(demuxer.TryStart(content));
        demuxer.Append(content);
        return demuxer.Build();
    }

    /// <summary>Издатель новостей с медиа на своём канале.</summary>
    private async Task<(LiteDbLocalStore Store, PublishMediaPost Publish)> CreatePublisherAsync(CancellationToken cancellationToken)
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _stores.Add(store);

        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(cancellationToken);

        var publish = new PublishMediaPost(
            store,
            vault,
            signer,
            clock,
            new SkiaMediaPipeline(),
            null,
            new SkiaPhotoEditor(),
            new WebmVideoPipeline());

        return (store, publish);
    }

    /// <summary>Источник видео в памяти: файл целиком в оперативной памяти.</summary>
    private sealed class MemorySource(byte[] content) : IMediaPlaybackSource
    {
        public long AvailableBytes => content.LongLength;

        public long TotalBytes => content.LongLength;

        public byte[] Read(long offset, int length)
        {
            if (offset < 0 || offset >= content.LongLength)
            {
                return [];
            }

            var count = (int)Math.Min(length, content.LongLength - offset);
            return content.AsSpan((int)offset, count).ToArray();
        }
    }
}
