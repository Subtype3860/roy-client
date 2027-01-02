using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Roy.Platform.Abstractions;

namespace Roy.Android;

/// <summary>
/// Фоновая работа на Android (§4.3): foreground service с типом dataSync.
/// Приложение живёт в фоне, пока пользователь включил фоновый режим;
/// по умолчанию режим выключен, и после перезагрузки сам не включается (Q-09).
/// </summary>
public sealed class AndroidBackgroundRunner : IBackgroundRunner
{
    private readonly Context _context;

    public AndroidBackgroundRunner(Context context) => _context = context;

    public bool IsBackgroundSupported => true;

    /// <summary>Запускает foreground service: приложение продолжает синхронизацию.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var intent = new Intent(_context, typeof(RoyBackgroundService));

            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                _context.StartForegroundService(intent);
            }
            else
            {
                _context.StartService(intent);
            }
        }
        catch (Exception)
        {
            // Фоновая работа не обязательна: приложение продолжает работать в окне.
        }

        return Task.CompletedTask;
    }

    /// <summary>Останавливает foreground service.</summary>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _context.StopService(new Intent(_context, typeof(RoyBackgroundService)));
        }
        catch (Exception)
        {
            // Остановка не должна приводить к падению приложения.
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Служба фоновой работы: держит процесс живым и показывает честное уведомление
/// о том, что приложение работает в фоне (§4.3).
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeSpecialUse)]
public sealed class RoyBackgroundService : Service
{
    private const string ChannelId = "roy-background";
    private const int NotificationId = 2001;

    public override Android.Content.IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var notification = BuildNotification();

        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake)
            {
                // Android 14 и новее: особый тип foreground service с подтипом,
                // объявленным в манифесте (Q-09, MD-07).
                StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            }
            else
            {
                StartForeground(NotificationId, notification);
            }
        }
        catch (Exception)
        {
            // Особый тип может быть отклонён системой: тогда служба останавливается,
            // а приложение продолжает работать в окне (§4.3).
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        return StartCommandResult.Sticky;
    }

    /// <summary>Уведомление фоновой работы: приложение не скрывает свою активность.</summary>
    private Notification BuildNotification()
    {
        var manager = (NotificationManager?)GetSystemService(Context.NotificationService);
        if (manager is not null)
        {
            var channel = new NotificationChannel(ChannelId, "Фоновая работа", NotificationImportance.Low);
            manager.CreateNotificationChannel(channel);
        }

        return new Notification.Builder(this, ChannelId)
            .SetContentTitle("Рой")
            .SetContentText("Синхронизация и готовность принимать звонки")
            .SetSmallIcon(Android.Resource.Drawable.IcDialogInfo)
            .SetOngoing(true)
            .Build();
    }
}
