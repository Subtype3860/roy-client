using System.Diagnostics;
using System.Text.Json;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;
using Roy.Platform.Desktop;

namespace Roy.Desktop;

/// <summary>
/// Стенд замера бюджетов §10.1 (AC-22): конвертация ролика, публикация фото,
/// запуск встроенного плеера и скорость раздачи в локальной сети.
/// Отчёт пишется в JSON: по нему видно, какие показатели измерены на этой машине,
/// а какие требуют другого эталона (Galaxy A55, мобильная сеть).
/// </summary>
internal static class MediaBenchHost
{
    public static async Task<int> RunAsync(BenchOptions options, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(options.Artifacts);

        var report = new BenchReport
        {
            StartedAt = DateTimeOffset.UtcNow,
            Machine = Environment.MachineName,
            Os = Environment.OSVersion.VersionString,
            Processor = Environment.ProcessorCount,
            Runtime = Environment.Version.ToString(),
            BudgetMs = options.BudgetMs,
        };

        // 1. Конвертация ролика: 1080p → WebM VP9 + Opus (§10.1).
        report.Conversion = await MeasureConversionAsync(options, cancellationToken).ConfigureAwait(false);

        // 2. Фото от «Применить» до поста (§10.1): не более 3 с.
        report.Photo = await MeasurePhotoAsync(options, cancellationToken).ConfigureAwait(false);

        // 3. Запуск готового WebM (§10.1): не более 500 мс на ПК.
        report.Player = await MeasurePlayerAsync(options, report.Conversion, cancellationToken).ConfigureAwait(false);

        // 4. Раздача в локальной сети (§10.1): не менее 5 МБ/с.
        report.Seeding = await MeasureSeedingAsync(options, cancellationToken).ConfigureAwait(false);

        report.FinishedAt = DateTimeOffset.UtcNow;

        var path = Path.Combine(options.Artifacts, "bench-media.json");
        await File.WriteAllTextAsync(
            path,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            cancellationToken).ConfigureAwait(false);

        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    /// <summary>
    /// Конвертация ролика: исходник 1080p готовится один раз и кладётся в каталог
    /// артефактов, дальше измеряется только перекодирование.
    /// </summary>
    private static async Task<ConversionMetric> MeasureConversionAsync(BenchOptions options, CancellationToken cancellationToken)
    {
        var metric = new ConversionMetric();
        var frames = Math.Max(1, options.Seconds * 30);
        var sourcePath = Path.Combine(options.Artifacts, $"source-1080p-{frames}f.webm");

        if (File.Exists(sourcePath))
        {
            metric.SourceBytes = new FileInfo(sourcePath).Length;
            metric.SourceReused = true;
        }
        else
        {
            var build = Stopwatch.StartNew();
            var source = DemoVideoFactory.CreateSampleWebm(1920, 1080, frames, 30);
            build.Stop();

            await File.WriteAllBytesAsync(sourcePath, source, cancellationToken).ConfigureAwait(false);
            metric.SourceBytes = source.LongLength;
            metric.SourceBuildMs = build.ElapsedMilliseconds;
        }

        var content = await File.ReadAllBytesAsync(sourcePath, cancellationToken).ConfigureAwait(false);

        // 1. Решение по бюджету: какой профиль укладывается в отведённое время.
        var pipeline = new WebmVideoPipeline(budgetMs: options.BudgetMs);

        var watch = Stopwatch.StartNew();
        var result = pipeline.ConvertVideo(content);
        watch.Stop();

        metric.ElapsedMs = watch.ElapsedMilliseconds;
        metric.Profile = result.Profile;
        metric.Width = result.Width;
        metric.Height = result.Height;
        metric.OutputBytes = result.Content?.LongLength ?? 0;
        metric.Ok = result.Converted;
        metric.Error = result.Error;
        metric.DecodeMsPerFrame = result.DecodeMsPerFrame;
        metric.EncodeMsPerMegapixel = result.EncodeMsPerMegapixel;

        if (result.Content is not null)
        {
            await File.WriteAllBytesAsync(
                Path.Combine(options.Artifacts, "converted-full.webm"),
                result.Content,
                cancellationToken).ConfigureAwait(false);
        }

        // 2. Измеренная скорость: короткий ролик 1080p конвертируется без ограничения
        // бюджета — полная конвертация 180 с занимает десятки минут, а по короткому
        // ролику время переносится на полный точно.
        var shortFrames = Math.Min(frames, 20 * 30);
        var shortPath = Path.Combine(options.Artifacts, $"source-1080p-{shortFrames}f.webm");
        var shortContent = await EnsureSourceAsync(shortPath, shortFrames, cancellationToken).ConfigureAwait(false);

        var openPipeline = new WebmVideoPipeline(budgetMs: long.MaxValue);
        var shortWatch = Stopwatch.StartNew();
        var shortResult = openPipeline.ConvertVideo(shortContent);
        shortWatch.Stop();

        metric.SpeedFrames = shortFrames;
        metric.SpeedElapsedMs = shortWatch.ElapsedMilliseconds;
        metric.SpeedMsPerFrame = shortFrames > 0 ? shortWatch.ElapsedMilliseconds / (double)shortFrames : 0;
        metric.SpeedProfile = shortResult.Profile;

        if (shortResult.Content is not null)
        {
            await File.WriteAllBytesAsync(
                Path.Combine(options.Artifacts, "converted.webm"),
                shortResult.Content,
                cancellationToken).ConfigureAwait(false);
        }

        // 3. Прогноз для полного ролика по каждому профилю.
        var full = new VideoSize(1920, 1080);
        metric.Forecast1080pMs = VideoBudget.EstimateMs(
            result.EncodeMsPerMegapixel, full, frames, result.DecodeMsPerFrame);
        metric.Forecast720pMs = VideoBudget.EstimateMs(
            result.EncodeMsPerMegapixel, VideoBudget.Fit(full, VideoBudget.Profiles[1]), frames, result.DecodeMsPerFrame);
        metric.Forecast480pMs = VideoBudget.EstimateMs(
            result.EncodeMsPerMegapixel, VideoBudget.Fit(full, VideoBudget.Profiles[2]), frames, result.DecodeMsPerFrame);
        metric.MaxSecondsAtBudget = VideoBudget.MaxDurationSeconds(
            result.EncodeMsPerMegapixel, full, options.BudgetMs, 30, result.DecodeMsPerFrame);

        return metric;
    }

    /// <summary>Исходник 1080p: готовится один раз и переиспользуется между прогонами.</summary>
    private static async Task<byte[]> EnsureSourceAsync(string path, int frames, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            var source = DemoVideoFactory.CreateSampleWebm(1920, 1080, frames, 30);
            await File.WriteAllBytesAsync(path, source, cancellationToken).ConfigureAwait(false);
        }

        return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Публикация фото: конвертация в WebP и появление поста в ленте (§10.1).</summary>
    private static async Task<PhotoMetric> MeasurePhotoAsync(BenchOptions options, CancellationToken cancellationToken)
    {
        var metric = new PhotoMetric();
        var root = Path.Combine(options.Artifacts, "photo-data");
        Directory.CreateDirectory(root);

        var store = new LiteDbLocalStore(Path.Combine(root, "bench.db"));
        var secrets = DesktopSecretStore.Create(Path.Combine(root, "secrets"));
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), secrets, store);
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(cancellationToken).ConfigureAwait(false);

        var pipeline = new SkiaMediaPipeline();
        var photo = DemoImageFactory.CreateSamplePng(3000, 4000);

        var convert = Stopwatch.StartNew();
        var converted = pipeline.ConvertPhoto(photo);
        convert.Stop();

        metric.ConvertMs = convert.ElapsedMilliseconds;
        metric.ConvertedBytes = converted?.Photo.LongLength ?? 0;

        var publish = new PublishMediaPost(store, vault, signer, clock, pipeline);
        var watch = Stopwatch.StartNew();
        var result = await publish.RunAsync(
            "Фото с эталона §10.1",
            [new MediaSource(photo)],
            allowComments: true,
            cancellationToken).ConfigureAwait(false);
        watch.Stop();

        metric.PublishMs = watch.ElapsedMilliseconds;
        metric.Ok = result.Published;
        metric.Error = result.Error;

        store.Dispose();
        return metric;
    }

    /// <summary>Запуск готового WebM во встроенном плеере (§10.1).</summary>
    private static async Task<PlayerMetric> MeasurePlayerAsync(
        BenchOptions options,
        ConversionMetric conversion,
        CancellationToken cancellationToken)
    {
        var metric = new PlayerMetric();
        var path = Path.Combine(options.Artifacts, "converted.webm");

        if (!File.Exists(path))
        {
            metric.Error = "Нет сконвертированного файла.";
            return metric;
        }

        var player = new WebmPlayer(new Vp9VideoDecoder(), new SystemClock(), new OpusAudioDecoder(), null);
        var watch = Stopwatch.StartNew();

        using var source = new FileMediaPlaybackSource(path, conversion.OutputBytes);
        var opened = await player.OpenAsync(source, verified: true, cancellationToken).ConfigureAwait(false);

        watch.Stop();
        metric.ElapsedMs = watch.ElapsedMilliseconds;
        metric.Ok = opened && player.IsReady;
        metric.DurationMs = player.DurationMs;
        metric.Error = player.ErrorMessage;

        player.Close();
        return metric;
    }

    /// <summary>
    /// Раздача файла в локальной сети: два узла libp2p на одной машине.
    /// Измеряется скорость передачи кусков (§10.1: не менее 5 МБ/с).
    /// </summary>
    private static async Task<SeedingMetric> MeasureSeedingAsync(BenchOptions options, CancellationToken cancellationToken)
    {
        var metric = new SeedingMetric();
        var root = Path.Combine(options.Artifacts, "seed-data");

        // Кэш прошлого прогона стирается: иначе файл уже лежит на диске и измеряется
        // не раздача, а сборка файла из кэша (AC-22).
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        Directory.CreateDirectory(root);

        await using var transportA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        await using var transportB = new LibP2pSyncTransport(listenHost: "127.0.0.1");

        await transportA.StartAsync(cancellationToken).ConfigureAwait(false);
        await transportB.StartAsync(cancellationToken).ConfigureAwait(false);

        transportA.AddPeer(transportB.ListenAddress);
        transportB.AddPeer(transportA.ListenAddress);

        var channel = "chan:bench";
        transportA.SubscribeChannel(channel);
        transportB.SubscribeChannel(channel);

        var cacheA = new FileMediaCache(Path.Combine(root, "cache-a"));
        var cacheB = new FileMediaCache(Path.Combine(root, "cache-b"));

        // Два роя: узлы стенда не должны мешать друг другу (§4.2).
        using var swarmA = new MonoTorrentSwarm(Path.Combine(root, "swarm-a"), "127.0.0.1");
        using var swarmB = new MonoTorrentSwarm(Path.Combine(root, "swarm-b"), "127.0.0.1");

        var mediaA = new MediaExchange(cacheA, transportA, swarmA);
        var mediaB = new MediaExchange(cacheB, transportB, swarmB);

        var content = new byte[options.SeedingBytes];
        for (var index = 0; index < content.Length; index++)
        {
            content[index] = (byte)((index * 31) & 0xFF);
        }

        var metainfo = MediaShareDescription.Describe(content, "bench-media", MediaLimits.DefaultPieceLength);
        var offer = await mediaA.ShareAsync(channel, metainfo, content, cancellationToken).ConfigureAwait(false);

        var watch = Stopwatch.StartNew();
        var fetch = mediaB.FetchAsync(channel, metainfo, offer.Sha256, cancellationToken);

        while (!fetch.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }

        var result = await fetch.ConfigureAwait(false);
        watch.Stop();

        metric.Bytes = content.LongLength;
        metric.ElapsedMs = watch.ElapsedMilliseconds;
        metric.BytesPerSecond = watch.Elapsed.TotalSeconds > 0
            ? content.LongLength / watch.Elapsed.TotalSeconds
            : 0;
        metric.Ok = result.Received;
        metric.Error = result.Error;

        return metric;
    }
}

/// <summary>Вид стенда замеров: бюджеты медиа или показатели интерфейса.</summary>
internal enum BenchKind
{
    /// <summary>Конвертация, публикация фото, плеер и раздача (§10.1, AC-22).</summary>
    Media,

    /// <summary>Лента, сохранение, орфография, перемотка и память (§10.1, AC-15).</summary>
    Ui,

    /// <summary>Прокрутка ленты: кадры настоящего окна (§10.1, AC-15).</summary>
    Scroll,
}

/// <summary>Параметры стенда замеров (§10.1).</summary>
internal sealed record BenchOptions(
    BenchKind Kind,
    string Artifacts,
    int Seconds,
    long BudgetMs,
    int SeedingBytes,
    int Posts,
    int ScrollSteps = 120,
    int ScrollStepPx = 120,
    int WindowWidth = 1200,
    int WindowHeight = 900)
{
    /// <summary>Постов в ленте для замера: §10.1 требует список из 1000 постов.</summary>
    public const int DefaultPosts = 1000;

    public static BenchOptions? TryParse(string[] args)
    {
        BenchKind? kind = null;
        string? artifacts = null;
        var seconds = 180;
        var budget = VideoBudget.DesktopBudgetMs;
        var seeding = 20 * 1024 * 1024;
        var posts = DefaultPosts;
        var scrollSteps = 120;
        var scrollStepPx = 120;
        var windowWidth = 1200;
        var windowHeight = 900;

        foreach (var arg in args)
        {
            if (arg.StartsWith("--bench=", StringComparison.OrdinalIgnoreCase))
            {
                kind = arg["--bench=".Length..].Trim().ToLowerInvariant() switch
                {
                    "media" => BenchKind.Media,
                    "ui" => BenchKind.Ui,
                    "scroll" => BenchKind.Scroll,
                    _ => (BenchKind?)null,
                };
            }
            else if (arg.StartsWith("--bench-artifacts=", StringComparison.OrdinalIgnoreCase))
            {
                artifacts = arg["--bench-artifacts=".Length..];
            }
            else if (arg.StartsWith("--bench-seconds=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--bench-seconds=".Length..], out var value) && value > 0)
            {
                seconds = value;
            }
            else if (arg.StartsWith("--bench-budget=", StringComparison.OrdinalIgnoreCase)
                     && long.TryParse(arg["--bench-budget=".Length..], out var limit) && limit > 0)
            {
                budget = limit;
            }
            else if (arg.StartsWith("--bench-seeding=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--bench-seeding=".Length..], out var size) && size > 0)
            {
                seeding = size;
            }
            else if (arg.StartsWith("--bench-posts=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--bench-posts=".Length..], out var count) && count > 0)
            {
                posts = count;
            }
            else if (arg.StartsWith("--bench-scroll-steps=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--bench-scroll-steps=".Length..], out var steps) && steps > 0)
            {
                scrollSteps = steps;
            }
            else if (arg.StartsWith("--bench-scroll-step=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--bench-scroll-step=".Length..], out var step) && step > 0)
            {
                scrollStepPx = step;
            }
            else if (arg.StartsWith("--bench-width=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--bench-width=".Length..], out var width) && width > 0)
            {
                windowWidth = width;
            }
            else if (arg.StartsWith("--bench-height=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--bench-height=".Length..], out var height) && height > 0)
            {
                windowHeight = height;
            }
        }

        if (kind is null)
        {
            return null;
        }

        return new BenchOptions(
            kind.Value,
            artifacts ?? Path.Combine(Environment.CurrentDirectory, "bench"),
            seconds,
            budget,
            seeding,
            posts,
            scrollSteps,
            scrollStepPx,
            windowWidth,
            windowHeight);
    }
}

/// <summary>Отчёт стенда: измеренные показатели и их бюджеты.</summary>
internal sealed class BenchReport
{
    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset FinishedAt { get; set; }

    public string Machine { get; set; } = string.Empty;

    public string Os { get; set; } = string.Empty;

    public int Processor { get; set; }

    public string Runtime { get; set; } = string.Empty;

    /// <summary>Бюджет конвертации, заданный стендом, мс (§10.1).</summary>
    public long BudgetMs { get; set; }

    public ConversionMetric? Conversion { get; set; }

    public PhotoMetric? Photo { get; set; }

    public PlayerMetric? Player { get; set; }

    public SeedingMetric? Seeding { get; set; }
}

/// <summary>Конвертация ролика: время, профиль и размер результата.</summary>
internal sealed class ConversionMetric
{
    public long SourceBytes { get; set; }

    public long SourceBuildMs { get; set; }

    public bool SourceReused { get; set; }

    public long ElapsedMs { get; set; }

    public string Profile { get; set; } = string.Empty;

    public int Width { get; set; }

    public int Height { get; set; }

    public long OutputBytes { get; set; }

    public bool Ok { get; set; }

    public string? Error { get; set; }

    /// <summary>Измеренная стоимость декодирования исходника на кадр, мс.</summary>
    public double DecodeMsPerFrame { get; set; }

    /// <summary>Измеренная стоимость кодирования мегапикселя кадра, мс.</summary>
    public double EncodeMsPerMegapixel { get; set; }

    /// <summary>Число кадров в замере скорости.</summary>
    public int SpeedFrames { get; set; }

    /// <summary>Время конвертации в замере скорости, мс.</summary>
    public long SpeedElapsedMs { get; set; }

    /// <summary>Миллисекунд на кадр в замере скорости.</summary>
    public double SpeedMsPerFrame { get; set; }

    /// <summary>Профиль замера скорости.</summary>
    public string SpeedProfile { get; set; } = string.Empty;

    /// <summary>Прогноз конвертации 180 с в 1080p, мс.</summary>
    public long Forecast1080pMs { get; set; }

    /// <summary>Прогноз конвертации 180 с в 720p, мс.</summary>
    public long Forecast720pMs { get; set; }

    /// <summary>Прогноз конвертации 180 с в 480p, мс.</summary>
    public long Forecast480pMs { get; set; }

    /// <summary>Предельная длительность ролика в бюджете, с.</summary>
    public int MaxSecondsAtBudget { get; set; }
}

/// <summary>Публикация фото: конвертация и появление поста.</summary>
internal sealed class PhotoMetric
{
    public long ConvertMs { get; set; }

    public long ConvertedBytes { get; set; }

    public long PublishMs { get; set; }

    public bool Ok { get; set; }

    public string? Error { get; set; }
}

/// <summary>Запуск готового WebM во встроенном плеере.</summary>
internal sealed class PlayerMetric
{
    public long ElapsedMs { get; set; }

    public long DurationMs { get; set; }

    public bool Ok { get; set; }

    public string? Error { get; set; }
}

/// <summary>Раздача файла в локальной сети.</summary>
internal sealed class SeedingMetric
{
    public long Bytes { get; set; }

    public long ElapsedMs { get; set; }

    public double BytesPerSecond { get; set; }

    public bool Ok { get; set; }

    public string? Error { get; set; }
}
