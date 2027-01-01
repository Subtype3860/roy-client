using Roy.Platform.Abstractions;

namespace Roy.Ios;

/// <summary>
/// Разрешения iOS (§4.3). Модули захвата делаются последним этапом, поэтому
/// камера и микрофон пока не запрашиваются; уведомления показываются, только
/// если пользователь уже разрешил их.
/// </summary>
public sealed class IosPermissions : IPermissionService
{
    public Task<bool> EnsureCameraAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task<bool> EnsureMicrophoneAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task<bool> EnsureNotificationsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}
