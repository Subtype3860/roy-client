using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Разрешения настольной ОС (§4.3). В Windows, Linux и macOS камера и микрофон
/// не требуют подтверждения во время работы приложения: доступ берётся при
/// открытии устройства, и система спрашивает сама при первом обращении.
/// Поэтому проверка всегда успешна, а отказ приходит при самом открытии.
/// </summary>
public sealed class DesktopPermissions : IPermissionService
{
    public Task<bool> EnsureCameraAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    public Task<bool> EnsureMicrophoneAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    /// <summary>
    /// Уведомления показывает системный трей: в Windows он есть, в других
    /// настольных ОС — заглушка, поэтому разрешение не выдаётся.
    /// </summary>
    public Task<bool> EnsureNotificationsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(OperatingSystem.IsWindows());
}
