using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Фоновая работа на ПК: трей включается пользователем явно (§4.3, CA-06).
/// Пока трей выключен, закрытие окна завершает приложение; когда включён —
/// приложение остаётся в трее и может принимать звонки в фоне.
/// </summary>
public sealed class DesktopBackgroundRunner : IBackgroundRunner
{
    private readonly ITrayIcon _tray;

    public DesktopBackgroundRunner(ITrayIcon tray)
    {
        _tray = tray;
    }

    /// <summary>Фоновый режим доступен, только если платформа умеет трей.</summary>
    public bool IsBackgroundSupported => _tray.IsSupported;

    /// <summary>Показывает значок в трее: приложение продолжает работать без окна.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _tray.Show("Рой — готов принимать звонки в фоне");
        return Task.CompletedTask;
    }

    /// <summary>Убирает значок: приложение работает, только пока открыто окно.</summary>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        _tray.Hide();
        return Task.CompletedTask;
    }
}
