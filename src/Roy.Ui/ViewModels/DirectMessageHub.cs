using Avalonia.Threading;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Messages;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Приём личных сообщений из сети (DM-02, DM-03): конверты проверяются, расшифровываются
/// и попадают в локальную историю. Экран диалога подписывается на событие.
///
/// Сеть работает в своём потоке, поэтому события поднимаются в потоке интерфейса:
/// список переписки обновляет модель представления (§9.1).
/// </summary>
public sealed class DirectMessageHub
{
    private readonly DirectMessaging _messaging;
    private readonly Action<Action> _post;

    /// <param name="post">
    /// Перевод действия в поток интерфейса. По умолчанию — диспетчер Avalonia;
    /// в тестах передаётся очередь, которую выполняет сам тест.
    /// </param>
    public DirectMessageHub(
        DirectMessaging messaging,
        INetworkSyncTransport network,
        Action<Action>? post = null)
    {
        _messaging = messaging;
        _post = post ?? (action => Dispatcher.UIThread.Post(action));
        network.SubscribeMessages(SyncMessageKinds.Direct, OnDirectMessage);
        network.SubscribeMessages(SyncMessageKinds.DirectAck, OnDirectAck);
    }

    /// <summary>Пришло новое личное сообщение.</summary>
    public event EventHandler<DirectMessageRecord>? MessageReceived;

    /// <summary>Изменился статус отправленного сообщения.</summary>
    public event EventHandler<string>? StatusChanged;

    private void OnDirectMessage(SyncMessage message)
        => _ = ReceiveAsync(message);

    private void OnDirectAck(SyncMessage message)
        => _ = ApplyAckAsync(message);

    private async Task ReceiveAsync(SyncMessage message)
    {
        try
        {
            var record = await _messaging.ReceiveAsync(message).ConfigureAwait(false);
            if (record is not null)
            {
                _post(() => MessageReceived?.Invoke(this, record));
            }
        }
        catch (Exception)
        {
            // Ошибка разбора одного конверта не должна ломать приём остальных.
        }
    }

    private async Task ApplyAckAsync(SyncMessage message)
    {
        try
        {
            var id = message.Payload["id"]?.GetValue<string>();
            if (await _messaging.ApplyAckAsync(message).ConfigureAwait(false) && !string.IsNullOrEmpty(id))
            {
                _post(() => StatusChanged?.Invoke(this, id));
            }
        }
        catch (Exception)
        {
            // Подтверждение не пришло: сообщение останется в статусе «отправлено».
        }
    }
}
