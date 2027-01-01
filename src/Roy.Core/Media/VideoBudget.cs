namespace Roy.Core.Media;

/// <summary>Размер кадра видео: ширина и высота в пикселях (§5.7).</summary>
public sealed record VideoSize(int Width, int Height);

/// <summary>
/// Бюджет конвертации видео (§10.1, AC-22): перекодирование ограничено по времени,
/// поэтому профиль публикации выбирается по прогнозу — если 1080p не укладывается,
/// включается 720p, затем 480p; если и это не укладывается, пользователю предлагается
/// сократить ролик. Мера скорости не зависит от разрешения: время кадра делится
/// на число пикселей, поэтому прогноз переносится на любой профиль.
/// </summary>
public static class VideoBudget
{
    /// <summary>Бюджет конвертации на настольном эталоне: 4 минуты (§10.1).</summary>
    public const long DesktopBudgetMs = 4 * 60 * 1000;

    /// <summary>Бюджет конвертации на мобильном эталоне с ускорением: 6 минут (§10.1).</summary>
    public const long MobileBudgetMs = 6 * 60 * 1000;

    /// <summary>Бюджет конвертации на мобильном эталоне без ускорения: 10 минут (§10.1).</summary>
    public const long MobileFallbackBudgetMs = 10 * 60 * 1000;

    /// <summary>Профили по убыванию качества: 1080p, 720p, 480p (§10.1).</summary>
    public static readonly IReadOnlyList<VideoSize> Profiles =
    [
        new VideoSize(1920, 1080),
        new VideoSize(1280, 720),
        new VideoSize(854, 480),
    ];

    /// <summary>Название профиля для интерфейса и отчёта.</summary>
    public static string NameOf(VideoSize size)
    {
        foreach (var profile in Profiles)
        {
            if (profile.Width == size.Width && profile.Height == size.Height)
            {
                return size.Height + "p";
            }
        }

        return size.Width + "x" + size.Height;
    }

    /// <summary>
    /// Скорость кодирования: миллисекунд на один мегапиксель кадра. Мера не зависит
    /// от разрешения — по ней прогнозируется время для любого профиля.
    /// </summary>
    public static double MillisecondsPerMegapixel(double measuredFrameMs, int width, int height)
        => width <= 0 || height <= 0 ? 0 : measuredFrameMs / (width * (double)height / 1_000_000d);

    /// <summary>
    /// Прогноз времени конвертации для профиля и числа кадров.
    /// </summary>
    /// <param name="msPerMegapixel">Стоимость кодирования мегапикселя кадра, мс.</param>
    /// <param name="size">Размер кадра результата.</param>
    /// <param name="frameCount">Число кадров в результате.</param>
    /// <param name="decodeMsPerFrame">
    /// Стоимость декодирования исходника на кадр, мс. Она не зависит от профиля
    /// результата: понижение разрешения уменьшает только кодирование.
    /// </param>
    public static long EstimateMs(
        double msPerMegapixel,
        VideoSize size,
        int frameCount,
        double decodeMsPerFrame = 0)
    {
        var megapixels = size.Width * (double)size.Height / 1_000_000d;
        var perFrame = msPerMegapixel * megapixels + Math.Max(0, decodeMsPerFrame);
        return (long)Math.Round(perFrame * Math.Max(0, frameCount));
    }

    /// <summary>
    /// Профиль, который укладывается в бюджет: по убыванию качества берётся первый
    /// подходящий. null — не укладывается ни один профиль.
    /// </summary>
    /// <param name="msPerMegapixel">Стоимость кодирования мегапикселя кадра, мс.</param>
    /// <param name="source">Разрешение исходника.</param>
    /// <param name="frameCount">Число кадров в результате.</param>
    /// <param name="budgetMs">Бюджет конвертации, мс.</param>
    /// <param name="decodeMsPerFrame">Стоимость декодирования исходника на кадр, мс.</param>
    public static VideoSize? Choose(
        double msPerMegapixel,
        VideoSize source,
        int frameCount,
        long budgetMs,
        double decodeMsPerFrame = 0)
    {
        foreach (var profile in Profiles)
        {
            var size = Fit(source, profile);
            if (EstimateMs(msPerMegapixel, size, frameCount, decodeMsPerFrame) <= budgetMs)
            {
                return profile;
            }
        }

        return null;
    }

    /// <summary>
    /// Предельная длительность ролика при самом маленьком профиле: если ролик длиннее,
    /// пользователю предлагается сократить его (AC-22).
    /// </summary>
    /// <param name="msPerMegapixel">Стоимость кодирования мегапикселя кадра, мс.</param>
    /// <param name="source">Разрешение исходника.</param>
    /// <param name="budgetMs">Бюджет конвертации, мс.</param>
    /// <param name="frameRate">Частота кадров результата.</param>
    /// <param name="decodeMsPerFrame">Стоимость декодирования исходника на кадр, мс.</param>
    public static int MaxDurationSeconds(
        double msPerMegapixel,
        VideoSize source,
        long budgetMs,
        int frameRate,
        double decodeMsPerFrame = 0)
    {
        var size = Fit(source, Profiles[^1]);
        var perFrame = msPerMegapixel * (size.Width * (double)size.Height / 1_000_000d)
            + Math.Max(0, decodeMsPerFrame);
        if (perFrame <= 0)
        {
            return 0;
        }

        return (int)Math.Floor(budgetMs / perFrame / Math.Max(1, frameRate));
    }

    /// <summary>
    /// Человекочитаемое время для интерфейса и отчёта: «45 с», «2 мин 20 с», «1 ч 5 мин».
    /// </summary>
    public static string DescribeElapsed(long milliseconds)
    {
        var totalSeconds = (int)Math.Round(Math.Max(0, milliseconds) / 1000d);
        if (totalSeconds < 60)
        {
            return totalSeconds + " с";
        }

        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        if (minutes < 60)
        {
            return seconds == 0 ? minutes + " мин" : minutes + " мин " + seconds + " с";
        }

        return minutes / 60 + " ч " + minutes % 60 + " мин";
    }

    /// <summary>Размер кадра в профиле: исходник не увеличивается.</summary>
    public static VideoSize Fit(VideoSize source, VideoSize profile)
    {
        if (source.Width <= 0 || source.Height <= 0)
        {
            return profile;
        }

        var scale = Math.Min(
            1d,
            Math.Min((double)profile.Width / source.Width, (double)profile.Height / source.Height));

        return new VideoSize(
            Math.Max(2, (int)Math.Round(source.Width * scale / 2) * 2),
            Math.Max(2, (int)Math.Round(source.Height * scale / 2) * 2));
    }
}
