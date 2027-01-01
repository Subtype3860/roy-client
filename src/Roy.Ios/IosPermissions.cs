using AVFoundation;
using Foundation;
using Roy.Platform.Abstractions;

namespace Roy.Ios;

/// <summary>
/// Разрешения iOS (§4.3). Камера запрашивается во время звонка и отпускается
/// вместе с ним: приложение не держит разрешение постоянно (§10.4).
/// </summary>
public sealed class IosPermissions : IPermissionService
{
    /// <summary>Тип носителя видео: стандартный код AVFoundation.</summary>
    private static readonly NSString VideoMediaType = new("vide");

    public Task<bool> EnsureCameraAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var status = AVCaptureDevice.GetAuthorizationStatus(VideoMediaType);

            if (status == AVAuthorizationStatus.Authorized)
            {
                return Task.FromResult(true);
            }

            if (status == AVAuthorizationStatus.Denied || status == AVAuthorizationStatus.Restricted)
            {
                return Task.FromResult(false);
            }

            // Решение ещё не принято: спрашиваем систему.
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            AVCaptureDevice.RequestAccessForMediaType(
                VideoMediaType,
                granted => completion.TrySetResult(granted));

            return completion.Task;
        }
        catch (Exception)
        {
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// Микрофон: модуля захвата на iOS пока нет, поэтому разрешение
    /// не запрашивается (звонок идёт с честно названным тестовым сигналом).
    /// </summary>
    public Task<bool> EnsureMicrophoneAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task<bool> EnsureNotificationsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}
