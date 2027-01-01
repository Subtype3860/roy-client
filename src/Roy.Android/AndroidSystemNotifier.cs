using Android.App;
using Android.Content;
using Android.OS;
using Roy.Platform.Abstractions;

namespace Roy.Android;

/// <summary>
/// Системные уведомления Android (§4.3, ST-02): канал уведомлений и
/// NotificationManager. Уведомлений без согласия пользователя приложение
/// не показывает — разрешение запрашивается отдельно.
/// </summary>
public sealed class AndroidSystemNotifier : ISystemNotifier
{
    private const string ChannelId = "roy-events";

    private readonly Context _context;
    private int _nextId = 1000;

    public AndroidSystemNotifier(Context context) => _context = context;

    /// <summary>Канал уведомлений появился в Android 8.0.</summary>
    public bool IsSupported => Build.VERSION.SdkInt >= BuildVersionCodes.O;

    public void Show(SystemNotification notification)
    {
        if (!IsSupported)
        {
            return;
        }

        try
        {
            EnsureChannel();

            var builder = new Notification.Builder(_context, ChannelId)
                .SetContentTitle(notification.Title)
                .SetContentText(notification.Text)
                .SetSmallIcon(Android.Resource.Drawable.IcDialogInfo)
                .SetAutoCancel(true);

            var manager = (NotificationManager?)_context.GetSystemService(Context.NotificationService);
            manager?.Notify(NextId(), builder.Build());
        }
        catch (Exception)
        {
            // Уведомление — необязательный слой: его отсутствие не ломает звонок.
        }
    }

    /// <summary>Канал уведомлений: без него уведомления не показываются.</summary>
    private void EnsureChannel()
    {
        var manager = (NotificationManager?)_context.GetSystemService(Context.NotificationService);
        if (manager is null)
        {
            return;
        }

        var channel = new NotificationChannel(
            ChannelId,
            "События Роя",
            NotificationImportance.Default);

        manager.CreateNotificationChannel(channel);
    }

    private int NextId() => _nextId++;
}
