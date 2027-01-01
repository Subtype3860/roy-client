using Roy.Core.Media;
using Roy.Infrastructure.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Бюджет конвертации видео (§10.1, AC-22): профиль публикации выбирается по прогнозу
/// времени — если 1080p не укладывается, включается 720p, затем 480p; если и это
/// не укладывается, пользователю предлагается сократить ролик.
/// </summary>
public sealed class VideoBudgetTests
{
    [Fact]
    public void Быстрая_машина_оставляет_профиль_1080p()
    {
        // 10 мс на кадр 1080p: 180 с ролика укладывается в бюджет 4 минуты.
        var perMegapixel = VideoBudget.MillisecondsPerMegapixel(10, 1920, 1080);

        var profile = VideoBudget.Choose(perMegapixel, new VideoSize(1920, 1080), 5400, VideoBudget.DesktopBudgetMs);

        Assert.NotNull(profile);
        Assert.Equal(1920, profile!.Width);
        Assert.Equal(1080, profile.Height);
    }

    [Fact]
    public void Медленная_машина_переходит_на_720p()
    {
        // 60 мс на кадр 1080p: 1080p не укладывается, 720p — укладывается.
        var perMegapixel = VideoBudget.MillisecondsPerMegapixel(60, 1920, 1080);

        var profile = VideoBudget.Choose(perMegapixel, new VideoSize(1920, 1080), 5400, VideoBudget.DesktopBudgetMs);

        Assert.NotNull(profile);
        Assert.Equal(1280, profile!.Width);
        Assert.Equal(720, profile.Height);
    }

    [Fact]
    public void Очень_медленная_машина_переходит_на_480p()
    {
        // 120 мс на кадр 1080p: укладывается только 480p.
        var perMegapixel = VideoBudget.MillisecondsPerMegapixel(120, 1920, 1080);

        var profile = VideoBudget.Choose(perMegapixel, new VideoSize(1920, 1080), 5400, VideoBudget.DesktopBudgetMs);

        Assert.NotNull(profile);
        Assert.Equal(854, profile!.Width);
        Assert.Equal(480, profile.Height);
    }

    [Fact]
    public void Ни_один_профиль_не_укладывается_в_бюджет()
    {
        var perMegapixel = VideoBudget.MillisecondsPerMegapixel(1000, 1920, 1080);

        var profile = VideoBudget.Choose(perMegapixel, new VideoSize(1920, 1080), 5400, VideoBudget.DesktopBudgetMs);

        Assert.Null(profile);
    }

    [Fact]
    public void Маленький_исходник_не_увеличивается()
    {
        var perMegapixel = VideoBudget.MillisecondsPerMegapixel(10, 1920, 1080);

        var profile = VideoBudget.Choose(perMegapixel, new VideoSize(640, 360), 600, VideoBudget.DesktopBudgetMs);
        var size = VideoBudget.Fit(new VideoSize(640, 360), profile!);

        Assert.Equal(640, size.Width);
        Assert.Equal(360, size.Height);
    }

    [Fact]
    public void Предельная_длительность_считается_по_самому_малому_профилю()
    {
        var perMegapixel = VideoBudget.MillisecondsPerMegapixel(1000, 1920, 1080);

        var limit = VideoBudget.MaxDurationSeconds(
            perMegapixel,
            new VideoSize(1920, 1080),
            VideoBudget.DesktopBudgetMs,
            30);

        // 480p: 1000 мс на мегапиксель, 0,41 Мп → 410 мс на кадр, 30 кадров в секунду.
        Assert.True(limit > 0, "Предельная длительность не посчитана.");
        Assert.True(limit < 180, "Предельная длительность не должна превышать 180 с.");
    }

    [Fact]
    public void Ролик_не_укладывается_в_бюджет_сообщает_о_сокращении()
    {
        // Бюджет в одну миллисекунду: ни один профиль не подходит.
        var pipeline = new WebmVideoPipeline(budgetMs: 1);
        var source = DemoVideoFactory.CreateSampleWebm(320, 180, 6);

        var result = pipeline.ConvertVideo(source);

        Assert.False(result.Converted);
        Assert.Contains("сократите", result.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Стоимость_декодирования_учитывается_в_прогнозе()
    {
        // Кодирование 10 мс на мегапиксель, декодирование исходника — 40 мс на кадр.
        var perMegapixel = VideoBudget.MillisecondsPerMegapixel(10, 1920, 1080);

        var withoutDecode = VideoBudget.EstimateMs(perMegapixel, new VideoSize(1920, 1080), 5400);
        var withDecode = VideoBudget.EstimateMs(perMegapixel, new VideoSize(1920, 1080), 5400, 40);

        // Декодирование добавляется целиком: 40 мс на кадр × 5400 кадров.
        Assert.Equal(withoutDecode + (40 * 5400), withDecode);
    }

    [Fact]
    public void Декодирование_понижает_профиль_публикации()
    {
        // Кодирование 10 мс на мегапиксель: 1080p укладывается в бюджет.
        var perMegapixel = VideoBudget.MillisecondsPerMegapixel(10, 1920, 1080);
        var source = new VideoSize(1920, 1080);

        var fast = VideoBudget.Choose(perMegapixel, source, 5400, VideoBudget.DesktopBudgetMs);
        Assert.NotNull(fast);
        Assert.Equal(1920, fast!.Width);

        // Декодирование исходника 37 мс на кадр: 1080p уже не укладывается,
        // а 720p ещё укладывается.
        var withDecode = VideoBudget.Choose(perMegapixel, source, 5400, VideoBudget.DesktopBudgetMs, 37);
        Assert.NotNull(withDecode);
        Assert.Equal(1280, withDecode!.Width);
        Assert.Equal(720, withDecode.Height);
    }

    [Fact]
    public void Предельная_длительность_учитывает_декодирование()
    {
        var perMegapixel = VideoBudget.MillisecondsPerMegapixel(10, 1920, 1080);

        var limit = VideoBudget.MaxDurationSeconds(
            perMegapixel,
            new VideoSize(1920, 1080),
            VideoBudget.DesktopBudgetMs,
            30,
            60);

        // 480p: кодирование 4,1 мс на кадр плюс декодирование 60 мс.
        Assert.True(limit > 0, "Предельная длительность не посчитана.");
        Assert.True(limit < 180, "Предельная длительность не должна превышать 180 с.");
    }

    [Fact]
    public void Конвертация_показывает_время_и_профиль()
    {
        var pipeline = new WebmVideoPipeline();
        var source = DemoVideoFactory.CreateSampleWebm(320, 180, 6);

        var result = pipeline.ConvertVideo(source);

        Assert.True(result.Converted, result.Error);
        Assert.True(result.ElapsedMs >= 0, "Время конвертации не измерено.");
        Assert.False(string.IsNullOrWhiteSpace(result.Profile));
        Assert.Equal(320, result.Width);
        Assert.Equal(180, result.Height);
    }
}
