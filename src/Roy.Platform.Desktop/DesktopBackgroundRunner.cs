using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Фоновая работа на ПК: трей включается пользователем явно (§4.3). Текущая реализация —
/// заглушка этапа 1: без трея закрытие окна завершает приложение.
/// </summary>
public sealed class DesktopBackgroundRunner : IBackgroundRunner
{
    public bool IsBackgroundSupported => false;

    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}