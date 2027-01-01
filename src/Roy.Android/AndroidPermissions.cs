using Android.Content.PM;
using Android.OS;
using Roy.Platform.Abstractions;

namespace Roy.Android;

/// <summary>
/// Разрешения Android (§4.3). Камера и микрофон пока не запрашиваются: модули
/// захвата делаются последним этапом, поэтому звонок идёт с тестовым сигналом,
/// а уведомления показываются, только если разрешение уже выдано.
/// </summary>
public sealed class AndroidPermissions : IPermissionService
{
    public Task<bool> EnsureCameraAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task<bool> EnsureMicrophoneAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task<bool> EnsureNotificationsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Разрешение на уведомления появилось в Android 13.
            if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu)
            {
                return Task.FromResult(true);
            }

            var context = Android.App.Application.Context;
            var granted = context.CheckSelfPermission(Android.Manifest.Permission.PostNotifications)
                == Permission.Granted;

            return Task.FromResult(granted);
        }
        catch (Exception)
        {
            return Task.FromResult(false);
        }
    }
}
