using SIPSorcery.VP9;
using SIPSorceryMedia.Abstractions;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Встроенный WebM-плеер (§5.8, PL-01…PL-04): файл из кэша раздачи, свой
/// декодер VP9, состояния воспроизведения, перемотка в пределах буфера и
/// запрет на файлы, не прошедшие проверку.
/// </summary>
public sealed class WebmPlayerTests
{
    private const int FrameWidth = 64;
    private const int FrameHeight = 64;

    [Fact]
    public async Task Кадр_декодируется_и_показывается()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = BuildVideoFile();
        var player = new WebmPlayer(new Vp9VideoDecoder(), new SystemClock());

        var frames = new List<DecodedVideoFrame>();
        player.FrameReady += (_, frame) => frames.Add(frame);

        Assert.True(await player.OpenAsync(new MemorySource(file), verified: true, ct));
        Assert.Equal(PlaybackState.Paused, player.State);

        player.Play();
        await player.AdvanceAsync(ct);

        Assert.Single(frames);
        Assert.Equal(FrameWidth, frames[0].Width);
        Assert.Equal(FrameHeight, frames[0].Height);

        // Декодированный кадр повторяет исходный цвет (VP9 слегка меняет значения).
        var pixel = frames[0].Bgra;
        Assert.InRange(pixel[0], 180, 255);
        Assert.InRange(pixel[1], 60, 140);
        Assert.InRange(pixel[2], 0, 90);
    }

    /// <summary>
    /// Контракт кадра: четыре байта на пиксель (BGRA) и непрозрачная альфа.
    /// Декодер VP9 отдаёт упакованный BGR, поэтому приведение проверяется.
    /// </summary>
    [Fact]
    public async Task Кадр_декодируется_в_формате_BGRA()
    {
        var ct = TestContext.Current.CancellationToken;
        var player = new WebmPlayer(new Vp9VideoDecoder(), new SystemClock());

        var frames = new List<DecodedVideoFrame>();
        player.FrameReady += (_, frame) => frames.Add(frame);

        Assert.True(await player.OpenAsync(new MemorySource(BuildVideoFile()), verified: true, ct));

        player.Play();
        await player.AdvanceAsync(ct);

        var frame = Assert.Single(frames);

        Assert.Equal(frame.Width * frame.Height * 4, frame.Bgra.Length);

        for (var pixel = 0; pixel < frame.Width * frame.Height; pixel++)
        {
            Assert.Equal(255, frame.Bgra[pixel * 4 + 3]);
        }
    }

    [Fact]
    public async Task Демонстрационный_ролик_показывается_встроенным_плеером()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = DemoVideoFactory.CreateSampleWebm(320, 180, frames: 6, frameRate: 30);
        var player = new WebmPlayer(new Vp9VideoDecoder(), new SystemClock());

        var frames = new List<DecodedVideoFrame>();
        player.FrameReady += (_, frame) => frames.Add(frame);

        Assert.True(await player.OpenAsync(new MemorySource(file), verified: true, ct));

        player.Play();
        await player.AdvanceAsync(ct);

        Assert.Single(frames);
        Assert.Equal(320, frames[0].Width);
        Assert.Equal(180, frames[0].Height);
    }

    [Fact]
    public async Task Непроверенный_файл_не_воспроизводится()
    {
        var ct = TestContext.Current.CancellationToken;
        var player = new WebmPlayer(new Vp9VideoDecoder(), new SystemClock());

        var opened = await player.OpenAsync(new MemorySource(BuildVideoFile()), verified: false, ct);

        Assert.False(opened);
        Assert.Equal(PlaybackState.Error, player.State);
        Assert.Contains("провер", player.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Пауза_останавливает_воспроизведение()
    {
        var ct = TestContext.Current.CancellationToken;
        var player = new WebmPlayer(new Vp9VideoDecoder(), new SystemClock());

        Assert.True(await player.OpenAsync(new MemorySource(BuildVideoFile()), verified: true, ct));

        player.Play();
        Assert.Equal(PlaybackState.Playing, player.State);

        player.Pause();
        Assert.Equal(PlaybackState.Paused, player.State);

        player.TogglePlayPause();
        Assert.Equal(PlaybackState.Playing, player.State);
    }

    [Fact]
    public async Task Перемотка_не_выходит_за_буфер()
    {
        var ct = TestContext.Current.CancellationToken;
        var player = new WebmPlayer(new Vp9VideoDecoder(), new SystemClock());

        Assert.True(await player.OpenAsync(new MemorySource(BuildVideoFile()), verified: true, ct));

        Assert.True(player.Seek(10_000));
        Assert.True(player.PositionMs <= player.BufferedMs);

        // Отрицательная позиция тоже допустима: плеер начинает с начала.
        Assert.True(player.Seek(-100));
        Assert.Equal(0, player.PositionMs);
    }

    [Fact]
    public async Task Громкость_и_заглушение_меняются()
    {
        var ct = TestContext.Current.CancellationToken;
        var player = new WebmPlayer(new Vp9VideoDecoder(), new SystemClock());

        Assert.True(await player.OpenAsync(new MemorySource(BuildVideoFile()), verified: true, ct));

        player.SetVolume(0.5);
        Assert.Equal(0.5, player.Volume);

        player.SetVolume(5);
        Assert.Equal(1, player.Volume);

        player.ToggleMute();
        Assert.True(player.IsMuted);

        player.ToggleFullScreen();
        Assert.True(player.IsFullScreen);
    }

    [Fact]
    public async Task Неполный_файл_даёт_буферизацию()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = BuildVideoFile();
        var truncated = file[..(SecondClusterOffset(file) + 3)];

        var clock = new StepClock();
        var player = new WebmPlayer(new Vp9VideoDecoder(), clock);
        Assert.True(await player.OpenAsync(new MemorySource(truncated), verified: true, ct));

        player.Play();

        // Позиция уходит за конец доступных кусков: плеер ждёт докачки (PL-02).
        // Время двигается по шагам: проверка не зависит от загрузки машины.
        clock.Advance(120);
        await player.AdvanceAsync(ct);

        Assert.Equal(PlaybackState.Buffering, player.State);
        Assert.True(player.BufferedMs < player.DurationMs);
    }

    /// <summary>
    /// Шаги воспроизведения не идут параллельно: иначе кадры приходят
    /// в случайном порядке и картинка откатывается назад.
    /// </summary>
    [Fact]
    public async Task Шаги_воспроизведения_не_идут_параллельно()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeDecoder();
        var player = new WebmPlayer(probe, new SystemClock());

        Assert.True(await player.OpenAsync(new MemorySource(BuildVideoFile()), verified: true, ct));

        player.Play();

        var steps = Enumerable.Range(0, 5).Select(_ => player.AdvanceAsync(ct)).ToArray();
        await Task.WhenAll(steps);

        Assert.Equal(1, probe.MaxConcurrency);
    }

    /// <summary>Декодер-счётчик: запоминает, сколько декодирований шло одновременно.</summary>
    private sealed class ProbeDecoder : IVideoFrameDecoder
    {
        private int _active;
        private int _max;

        public int MaxConcurrency => _max;

        public bool Supports(string codec) => true;

        public IReadOnlyList<DecodedVideoFrame> Decode(byte[] frame, int width, int height)
        {
            var active = Interlocked.Increment(ref _active);

            if (active > _max)
            {
                Interlocked.Exchange(ref _max, active);
            }

            // Долгое декодирование: без защиты шаги наложились бы друг на друга.
            Thread.Sleep(40);
            Interlocked.Decrement(ref _active);

            return [new DecodedVideoFrame(width, height, new byte[width * height * 4])];
        }
    }

    /// <summary>
    /// Готовит настоящий WebM: кадр кодируется встроенным кодеком VP9 и
    /// записывается в контейнер собственным муксером.
    /// </summary>
    private static byte[] BuildVideoFile()
    {
        var codec = new VP9Codec(500, 8, 30, 1);

        var raw = new byte[FrameWidth * FrameHeight * 4];
        for (var index = 0; index < raw.Length; index += 4)
        {
            raw[index] = 240;      // B
            raw[index + 1] = 90;   // G
            raw[index + 2] = 20;   // R
            raw[index + 3] = 255;  // A
        }

        var encoded = codec.EncodeVideo(
            FrameWidth,
            FrameHeight,
            raw,
            VideoPixelFormatsEnum.Bgra,
            VideoCodecsEnum.VP9);

        var writer = new WebmWriter(FrameWidth, FrameHeight, frameRate: 30);
        writer.WriteVideoFrame(encoded, 0, isKeyFrame: true);
        writer.WriteVideoFrame(encoded, 1000, isKeyFrame: true);
        writer.WriteVideoFrame(encoded, 2000, isKeyFrame: true);
        return writer.ToArray();
    }

    /// <summary>Смещение второго кластера: первый кластер в файле один, второй — начало продолжения.</summary>
    private static int SecondClusterOffset(byte[] file)
    {
        ReadOnlySpan<byte> cluster = [0x1F, 0x43, 0xB6, 0x75];

        var first = file.AsSpan().IndexOf(cluster);
        Assert.True(first >= 0);

        var second = file.AsSpan(first + cluster.Length).IndexOf(cluster);
        Assert.True(second >= 0);

        return first + cluster.Length + second;
    }

    /// <summary>
    /// Часы теста: монотонное время двигается по шагам, поэтому состояние плеера
    /// не зависит от загрузки машины.
    /// </summary>
    private sealed class StepClock : IClock
    {
        private long _ticks = DateTime.UtcNow.Ticks;

        public DateTimeOffset UtcNow => new(_ticks, TimeSpan.Zero);

        public DateTimeOffset MonotonicUtcNow => new(_ticks, TimeSpan.Zero);

        public void Advance(long milliseconds)
            => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
    }

    /// <summary>Источник в памяти: так же, как файл в локальном кэше раздачи.</summary>
    private sealed class MemorySource : IMediaPlaybackSource
    {
        private readonly byte[] _data;

        public MemorySource(byte[] data) => _data = data;

        public long AvailableBytes => _data.Length;

        public long TotalBytes => _data.Length;

        public byte[] Read(long offset, int length)
        {
            if (offset < 0 || length <= 0 || offset >= _data.Length)
            {
                return [];
            }

            var count = (int)Math.Min(length, _data.Length - offset);
            return _data.AsSpan((int)offset, count).ToArray();
        }
    }
}
