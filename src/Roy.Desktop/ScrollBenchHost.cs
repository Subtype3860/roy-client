using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Roy.Application.UseCases;
using Roy.Ui;
using Roy.Ui.ViewModels;
using Roy.Ui.Views;

namespace Roy.Desktop;

/// <summary>
/// Стенд замера прокрутки ленты (§10.1, AC-15).
///
/// Отличие от стенда `--bench=ui`: там измерялась работа на страницу данных,
/// здесь — кадр прокрутки: раскладка, создание карточек, виртуализация и
/// отрисовка настоящего окна. Стенд рисует кадры по-настоящему (Skia) и
/// сохраняет снимок отрисованного кадра рядом с отчётом.
/// </summary>
internal static class ScrollBenchHost
{
    /// <summary>Бюджет кадра 60 fps, мс (§10.1: 60 fps, не ниже 55 в медиане).</summary>
    private const double FrameBudgetMs = 16.7;

    /// <summary>Долгий кадр: дольше трёх бюджетов — это уже блокировка потока.</summary>
    private const double LongFrameMs = 50;

    /// <summary>Нижняя граница частоты кадров, §10.1.</summary>
    private const double MinFps = 55;

    /// <summary>Кадров прогрева: создание списка и разогрев кода.</summary>
    private const int WarmupFrames = 10;

    /// <summary>Кадров без перерисовки: оценка накладных расходов измерения.</summary>
    private const int IdleFrames = 30;

    public static async Task<int> RunAsync(BenchOptions options, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        var root = Path.Combine(options.Artifacts, "scroll-data");

        // Данные прошлого прогона стираются: иначе лента измеряется по кэшу.
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        using var data = await BenchData.PrepareAsync(root, options.Posts, cancellationToken).ConfigureAwait(false);

        var report = new ScrollBenchReport
        {
            StartedAt = DateTimeOffset.UtcNow,
            Machine = Environment.MachineName,
            Os = Environment.OSVersion.VersionString,
            Processor = Environment.ProcessorCount,
            Runtime = Environment.Version.ToString(),
            Posts = options.Posts,
            Steps = options.ScrollSteps,
            StepPx = options.ScrollStepPx,
            WindowWidth = options.WindowWidth,
            WindowHeight = options.WindowHeight,
            RenderMode = "Skia: настоящая отрисовка кадра",
        };

        // Лента готовится до окна: замер идёт по готовому списку постов,
        // иначе в кадр попадала бы ещё и догрузка страниц из базы.
        var feed = new FeedViewModel(new ReadFeed(data.Store));
        await feed.RefreshAsync().ConfigureAwait(false);

        while (feed.HasMoreItems)
        {
            await feed.LoadMoreCommand.ExecuteAsync(null).ConfigureAwait(false);
        }

        report.FeedItems = feed.Items.Count;

        using var ui = new ScrollUi();
        var metrics = await ui.InvokeAsync(() => Measure(options, feed)).ConfigureAwait(false);

        report.ScrollExtentPx = metrics.ExtentPx;
        report.ViewportPx = metrics.ViewportPx;
        report.ScrolledPx = metrics.ScrolledPx;
        report.RealizedCardsMax = metrics.RealizedCardsMax;
        report.Samples = metrics.FrameMs;
        report.ColdFrameMaxMs = metrics.ColdMs.Length > 0 ? metrics.ColdMs.Max() : 0;
        report.ColdFrameMedianMs = Median(metrics.ColdMs);
        report.NoRepaintFrameMedianMs = Median(metrics.IdleMs);

        report.FrameMedianMs = Median(metrics.FrameMs);
        report.FrameP95Ms = Percentile(metrics.FrameMs, 95);
        report.FrameMaxMs = metrics.FrameMs.Length > 0 ? metrics.FrameMs.Max() : 0;
        report.FrameMinMs = metrics.FrameMs.Length > 0 ? metrics.FrameMs.Min() : 0;
        report.LayoutMedianMs = Median(metrics.LayoutMs);
        report.PaintMedianMs = Median(metrics.PaintMs);
        report.MedianFps = report.FrameMedianMs > 0 ? 1000 / report.FrameMedianMs : 0;
        report.P95Fps = report.FrameP95Ms > 0 ? 1000 / report.FrameP95Ms : 0;

        // Кадры сверх бюджета и долгие кадры: они и есть «блокировка потока».
        report.OverBudgetFrames = metrics.FrameMs.Count(value => value > FrameBudgetMs);
        report.LongFrames = metrics.FrameMs.Count(value => value > LongFrameMs);
        report.UiBlockedMaxMs = report.FrameMaxMs;

        report.FrameCaptured = metrics.Captured;
        report.FrameDistinctColors = metrics.DistinctColors;
        report.FrameInkShare = metrics.InkShare;
        report.FrameNote = metrics.Note;
        report.FramePath = metrics.FramePath;

        // Итог: частота кадров в медиане не ниже 55 fps и ни одного долгого кадра.
        report.Ok = report.MedianFps >= MinFps && report.LongFrames == 0;

        report.FinishedAt = DateTimeOffset.UtcNow;
        report.ElapsedMs = watch.ElapsedMilliseconds;

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(
            Path.Combine(options.Artifacts, "bench-scroll.json"),
            json,
            cancellationToken).ConfigureAwait(false);

        Console.WriteLine(Describe(report));
        Console.WriteLine(json);
        return report.Ok ? 0 : 1;
    }

    /// <summary>
    /// Прокрутка настоящего окна с лентой. Идёт в потоке интерфейса Avalonia:
    /// и раскладка, и отрисовка кадра — работа одного потока, её и меряем.
    /// </summary>
    private static ScrollMetrics Measure(BenchOptions options, FeedViewModel feed)
    {
        var view = new FeedView { DataContext = feed };
        var window = new Window
        {
            Width = options.WindowWidth,
            Height = options.WindowHeight,
            Content = view,
        };

        window.Show();
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();

        var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

        if (scroll is null)
        {
            throw new InvalidOperationException("В ленте нет прокручиваемого списка.");
        }

        var panel = view.GetVisualDescendants().OfType<VirtualizingStackPanel>().FirstOrDefault();
        var cold = new List<double>();
        var frames = new List<double>();
        var layouts = new List<double>();
        var paints = new List<double>();
        var idle = new List<double>();
        var realized = 0;

        var extent = scroll.Extent.Height;
        var viewport = scroll.Viewport.Height;
        var maxOffset = Math.Max(0, extent - viewport);
        var offset = 0.0;

        // Прогрев: первые кадры включают создание списка и разогрев кода,
        // они меряются отдельно — иначе медиана прятала бы холодный старт.
        for (var index = 0; index < WarmupFrames; index++)
        {
            offset = Math.Min(maxOffset, offset + options.ScrollStepPx);
            cold.Add(Step(scroll, offset));
        }

        for (var index = 0; index < options.ScrollSteps; index++)
        {
            offset = Math.Min(maxOffset, offset + options.ScrollStepPx);

            var layoutWatch = Stopwatch.StartNew();
            scroll.Offset = new Vector(0, offset);
            Dispatcher.UIThread.RunJobs();
            layoutWatch.Stop();

            var paintWatch = Stopwatch.StartNew();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            paintWatch.Stop();

            frames.Add(layoutWatch.Elapsed.TotalMilliseconds + paintWatch.Elapsed.TotalMilliseconds);
            layouts.Add(layoutWatch.Elapsed.TotalMilliseconds);
            paints.Add(paintWatch.Elapsed.TotalMilliseconds);

            if (panel is not null)
            {
                realized = Math.Max(realized, panel.Children.Count);
            }
        }

        // Кадр без перерисовки: та же процедура замера, но окно не меняется.
        // Он показывает накладные расходы измерения — всё время кадра прокрутки
        // сверх этого — честная работа по раскладке и отрисовке.
        for (var index = 0; index < IdleFrames; index++)
        {
            var watch = Stopwatch.StartNew();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            watch.Stop();
            idle.Add(watch.Elapsed.TotalMilliseconds);
        }

        var shot = CaptureFrame(window, Path.Combine(options.Artifacts, "scroll-frame.png"));
        window.Close();

        return new ScrollMetrics(
            feed.Items.Count,
            extent,
            viewport,
            offset,
            realized,
            frames.ToArray(),
            layouts.ToArray(),
            paints.ToArray(),
            cold.ToArray(),
            idle.ToArray(),
            shot.Captured,
            shot.DistinctColors,
            shot.InkShare,
            shot.Note,
            shot.Path);
    }

    /// <summary>Один шаг прокрутки: раскладка и отрисовка кадра, мс.</summary>
    private static double Step(ScrollViewer scroll, double offset)
    {
        var watch = Stopwatch.StartNew();
        scroll.Offset = new Vector(0, offset);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
        watch.Stop();
        return watch.Elapsed.TotalMilliseconds;
    }

    /// Снимок отрисованного кадра: доказательство, что стенд рисует, а не
    /// считает в пустоту. Считается и заливка: сколько пикселей отличается от
    /// фона, и сколько разных цветов в кадре.
    /// </summary>
    private static FrameShot CaptureFrame(Window window, string path)
    {
        try
        {
            var visual = window.Content as Visual;

            if (visual is null)
            {
                return new FrameShot(false, 0, 0, "У окна нет содержимого.", path);
            }

            var width = (int)Math.Max(1, visual.Bounds.Width);
            var height = (int)Math.Max(1, visual.Bounds.Height);
            var target = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            target.Render(visual);

            var (ink, colors) = Analyze(target);
            target.Save(path, new PngBitmapEncoderOptions());

            return new FrameShot(true, colors, ink, string.Empty, path);
        }
        catch (Exception ex)
        {
            return new FrameShot(false, 0, 0, ex.Message, path);
        }
    }

    /// <summary>
    /// Разбор пикселей кадра: доля заливки (не фон) и число разных цветов.
    /// Пустой кадр даёт один-два цвета и нулевую заливку.
    /// </summary>
    private static (double Ink, int Colors) Analyze(Bitmap bitmap)
    {
        var size = bitmap.PixelSize;
        var stride = size.Width * 4;
        var buffer = Marshal.AllocHGlobal(stride * size.Height);

        try
        {
            bitmap.CopyPixels(new PixelRect(size), buffer, stride * size.Height, stride);

            var bytes = new byte[stride * size.Height];
            Marshal.Copy(buffer, bytes, 0, bytes.Length);

            var colors = new HashSet<int>();
            var ink = 0;
            var total = 0;

            for (var y = 0; y < size.Height; y += 2)
            {
                for (var x = 0; x < size.Width; x += 2)
                {
                    var index = (y * stride) + (x * 4);
                    var first = bytes[index];
                    var second = bytes[index + 1];
                    var third = bytes[index + 2];

                    var r = first;
                    var g = second;
                    var b = third;

                    total++;
                    colors.Add((r << 16) | (g << 8) | b);

                    // Бумага фона: #F3F0E8. Всё, что от неё отличается, — нарисованное.
                    // Порядок каналов (Rgba или Bgra) неизвестен, поэтому берётся
                    // меньшее из двух расстояний — так замер не зависит от формата.
                    var direct = Math.Abs(r - 0xF3) + Math.Abs(g - 0xF0) + Math.Abs(b - 0xE8);
                    var swapped = Math.Abs(b - 0xF3) + Math.Abs(g - 0xF0) + Math.Abs(r - 0xE8);

                    if (Math.Min(direct, swapped) > 24)
                    {
                        ink++;
                    }
                }
            }

            return (total > 0 ? (double)ink / total : 0, colors.Count);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Медиана: одиночные всплески не должны решать исход.</summary>
    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(value => value).ToList();
        return sorted[sorted.Count / 2];
    }

    /// <summary>Перцентиль: доля кадров, которые укладываются в бюджет.</summary>
    private static double Percentile(IReadOnlyList<double> values, double percent)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(value => value).ToList();
        var index = (int)Math.Ceiling(percent / 100 * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    /// <summary>Краткая сводка для консоли.</summary>
    private static string Describe(ScrollBenchReport report)
    {
        var lines = new List<string>
        {
            $"Стенд прокрутки: постов {report.Posts}, шагов {report.Steps}, шаг {report.StepPx} px, окно {report.WindowWidth}×{report.WindowHeight}",
            $"Кадр: медиана {report.FrameMedianMs:F2} мс ({report.MedianFps:F0} fps), p95 {report.FrameP95Ms:F2} мс, худший {report.FrameMaxMs:F2} мс",
            $"Раскладка: медиана {report.LayoutMedianMs:F2} мс, отрисовка: медиана {report.PaintMedianMs:F2} мс",
            $"Кадр без перерисовки: {report.NoRepaintFrameMedianMs:F3} мс (накладные расходы); холодный старт: худший {report.ColdFrameMaxMs:F2} мс",
            $"Кадров сверх бюджета 16,7 мс: {report.OverBudgetFrames}, долгих (свыше 50 мс): {report.LongFrames}",
            $"Прокручено {report.ScrolledPx:F0} px, карточек в кадре до {report.RealizedCardsMax} (виртуализация)",
        };

        if (report.FrameCaptured)
        {
            lines.Add($"Снимок кадра: {report.FramePath} — цветов {report.FrameDistinctColors}, заливка {report.FrameInkShare:P1}");
        }
        else
        {
            lines.Add($"Снимок кадра не снят: {report.FrameNote}");
        }

        lines.Add(report.Ok ? "Итог: бюджет §10.1 выполнен." : "Итог: бюджет §10.1 НЕ выполнен.");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// Поток интерфейса Avalonia в headless-режиме: окно и раскладка живут
    /// в нём, как в настоящем приложении.
    /// </summary>
    private sealed class ScrollUi : IDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        private readonly ManualResetEventSlim _ready = new(false);

        public ScrollUi()
        {
            var thread = new Thread(() =>
            {
                AppBuilder.Configure<Roy.Ui.App>()
                    .UseHeadless(new AvaloniaHeadlessPlatformOptions
                    {
                        // Настоящая отрисовка: стенд должен рисовать кадры,
                        // а не имитировать их (AC-15).
                        UseHeadlessDrawing = false,
                        ShouldRenderOnUIThread = true,
                    })
                    .UseSkia()
                    .WithInterFont()
                    .SetupWithoutStarting();

                _ready.Set();
                Dispatcher.UIThread.MainLoop(_lifetime.Token);
            })
            {
                IsBackground = true,
                Name = "roy-scroll-bench",
            };

            thread.Start();
            _ready.Wait();
        }

        /// <summary>Выполняет действие в потоке интерфейса Avalonia.</summary>
        public async Task<T> InvokeAsync<T>(Func<T> action)
            => await Dispatcher.UIThread.InvokeAsync(action);

        public void Dispose()
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            _ready.Dispose();
        }
    }

    /// <summary>Что показала одна прокрутка.</summary>
    private sealed record ScrollMetrics(
        int FeedItems,
        double ExtentPx,
        double ViewportPx,
        double ScrolledPx,
        int RealizedCardsMax,
        double[] FrameMs,
        double[] LayoutMs,
        double[] PaintMs,
        double[] ColdMs,
        double[] IdleMs,
        bool Captured,
        int DistinctColors,
        double InkShare,
        string Note,
        string FramePath);

    /// <summary>Снимок кадра и его разбор.</summary>
    private sealed record FrameShot(bool Captured, int DistinctColors, double InkShare, string Note, string Path);
}

/// <summary>Отчёт стенда прокрутки: измеренные кадры и их бюджеты.</summary>
internal sealed class ScrollBenchReport
{
    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset FinishedAt { get; set; }

    public string Machine { get; set; } = string.Empty;

    public string Os { get; set; } = string.Empty;

    public int Processor { get; set; }

    public string Runtime { get; set; } = string.Empty;

    /// <summary>Режим отрисовки стенда.</summary>
    public string RenderMode { get; set; } = string.Empty;

    /// <summary>Сколько постов наполнило ленту.</summary>
    public int Posts { get; set; }

    /// <summary>Сколько постов в списке ленты во время замера.</summary>
    public int FeedItems { get; set; }

    /// <summary>Сколько кадров прокрутки измерено.</summary>
    public int Steps { get; set; }

    /// <summary>Шаг прокрутки, px.</summary>
    public int StepPx { get; set; }

    public int WindowWidth { get; set; }

    public int WindowHeight { get; set; }

    /// <summary>Длина ленты, px.</summary>
    public double ScrollExtentPx { get; set; }

    /// <summary>Высота окна списка, px.</summary>
    public double ViewportPx { get; set; }

    /// <summary>Сколько прокручено за замер, px.</summary>
    public double ScrolledPx { get; set; }

    /// <summary>Сколько карточек было создано в кадре (виртуализация).</summary>
    public int RealizedCardsMax { get; set; }

    /// <summary>Худший кадр прогрева: создание списка и разогрев, мс.</summary>
    public double ColdFrameMaxMs { get; set; }

    /// <summary>Медиана кадров прогрева, мс.</summary>
    public double ColdFrameMedianMs { get; set; }

    /// <summary>Медиана кадра без перерисовки: накладные расходы измерения, мс.</summary>
    public double NoRepaintFrameMedianMs { get; set; }

    /// <summary>Медиана времени кадра, мс.</summary>
    public double FrameMedianMs { get; set; }

    /// <summary>95-й перцентиль времени кадра, мс.</summary>
    public double FrameP95Ms { get; set; }

    /// <summary>Худший кадр, мс.</summary>
    public double FrameMaxMs { get; set; }

    /// <summary>Лучший кадр, мс.</summary>
    public double FrameMinMs { get; set; }

    /// <summary>Медианная частота кадров, fps.</summary>
    public double MedianFps { get; set; }

    /// <summary>Частота кадров по 95-му перцентилю, fps.</summary>
    public double P95Fps { get; set; }

    /// <summary>Медиана раскладки (расчёт и создание карточек), мс.</summary>
    public double LayoutMedianMs { get; set; }

    /// <summary>Медиана отрисовки кадра, мс.</summary>
    public double PaintMedianMs { get; set; }

    /// <summary>Сколько кадров не уложились в бюджет 16,7 мс.</summary>
    public int OverBudgetFrames { get; set; }

    /// <summary>Сколько кадров заблокировали поток дольше 50 мс.</summary>
    public int LongFrames { get; set; }

    /// <summary>Самый долгий блок потока интерфейса, мс.</summary>
    public double UiBlockedMaxMs { get; set; }

    /// <summary>Удалось ли снять кадр окна.</summary>
    public bool FrameCaptured { get; set; }

    /// <summary>Сколько разных цветов в кадре.</summary>
    public int FrameDistinctColors { get; set; }

    /// <summary>Доля пикселей кадра, отличных от фона.</summary>
    public double FrameInkShare { get; set; }

    /// <summary>Путь к снимку кадра.</summary>
    public string FramePath { get; set; } = string.Empty;

    /// <summary>Почему кадр не снят (если не снят).</summary>
    public string FrameNote { get; set; } = string.Empty;

    /// <summary>Время каждого кадра, мс.</summary>
    public double[] Samples { get; set; } = [];

    public bool Ok { get; set; }

    public long ElapsedMs { get; set; }
}
