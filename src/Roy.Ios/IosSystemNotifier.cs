using Roy.Platform.Abstractions;
using UserNotifications;

namespace Roy.Ios;

/// <summary>
/// Системные уведомления iOS (§4.3, ST-02): центр уведомлений системы.
/// Показ требует согласия пользователя, поэтому уведомление не отправляется,
/// если разрешение не выдано.
/// </summary>
public sealed class IosSystemNotifier : ISystemNotifier
{
    public bool IsSupported => true;

    public void Show(SystemNotification notification)
    {
        try
        {
            var content = new UNMutableNotificationContent
            {
                Title = notification.Title,
                Body = notification.Text,
            };

            var request = UNNotificationRequest.FromIdentifier(
                Guid.NewGuid().ToString("N"),
                content,
                null);

            UNUserNotificationCenter.CurrentNotificationCenter.AddNotificationRequest(request, null);
        }
        catch (Exception)
        {
            // Уведомление — необязательный слой: его отсутствие не ломает звонок.
        }
    }
}
