using Android.Content.PM;
using Android.OS;
using Roy.Platform.Abstractions;

namespace Roy.Android;

/// <summary>
/// Разрешения Android (§4.3). Камера запрашивается во время звонка и отпускается
/// вместе с ним: приложение не держит разрешение постоянно (§10.4).
/// </summary>
public sealed class AndroidPermissions : IPermissionService
{
    /// <summary>Код запроса разрешения на камеру.</summary>
    private const int CameraRequestCode = 4201;

    public async Task<bool> EnsureCameraAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var context = Android.App.Application.Context;
            if (context.CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted)
            {
                return true;
            }

            var activity = MainActivity.Current;
            if (activity is null)
            {
                return false;
            }

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            MainActivity.PendingPermission = completion;

            // Запрос разрешения выполняется в потоке интерфейса.
            activity.RunOnUiThread(() =>
            {
                try
                {
                    activity.RequestPermissions(
                        [Android.Manifest.Permission.Camera],
                        CameraRequestCode);
                }
                catch (Exception)
                {
                    var pending = MainActivity.PendingPermission;
                    MainActivity.PendingPermission = null;
                    pending?.TrySetResult(false);
                }
            });

            using var registration = cancellationToken.Register(() => completion.TrySetResult(false));
            return await completion.Task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Микрофон: модуля захвата на Android пока нет, поэтому разрешение
    /// не запрашивается (звонок идёт с честно названным тестовым сигналом).
    /// </summary>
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
