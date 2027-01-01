using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Calls;

namespace Roy.Application.UseCases;

/// <summary>
/// Сигналинг звонка 1:1 (§5.10): предложение, ответ, ICE-кандидаты, отказ, занятость
/// и сигналы завершения (call.hangup / call.ended) идут по существующему P2P-каналу.
/// Каждый сигнал подписан ключом устройства: неподписанный, подделанный или отправленный
/// не из состава канала отбрасывается (CA-03). Сигналы проверяются по лимитам §4.4,
/// неизвестные и превышающие лимиты отбрасываются (§8.6).
/// </summary>
public sealed class CallSignaling
{
    private readonly INetworkSyncTransport _transport;
    private readonly ICallSignalAuthenticator _authenticator;

    public CallSignaling(INetworkSyncTransport transport, ICallSignalAuthenticator authenticator)
    {
        _transport = transport;
        _authenticator = authenticator;
    }

    public Task SendOfferAsync(string channelId, CallOfferPayload offer, CancellationToken cancellationToken = default)
        => PublishAsync(channelId, CallSignalCodec.ToJson(offer), cancellationToken);

    public Task SendAnswerAsync(string channelId, CallAnswerPayload answer, CancellationToken cancellationToken = default)
        => PublishAsync(channelId, CallSignalCodec.ToJson(answer), cancellationToken);

    public Task SendIceAsync(string channelId, CallIcePayload candidate, CancellationToken cancellationToken = default)
        => PublishAsync(channelId, CallSignalCodec.ToJson(candidate), cancellationToken);

    /// <summary>Сообщение о завершении звонка локальной стороной (§5.10).</summary>
    public Task SendHangupAsync(string channelId, CallHangupPayload hangup, CancellationToken cancellationToken = default)
        => PublishAsync(channelId, CallSignalCodec.ToJson(hangup), cancellationToken);

    /// <summary>Подтверждение завершения звонка (§5.10).</summary>
    public Task SendEndedAsync(string channelId, CallEndedPayload ended, CancellationToken cancellationToken = default)
        => PublishAsync(channelId, CallSignalCodec.ToJson(ended), cancellationToken);

    /// <summary>Отказ от вызова (§5.10).</summary>
    public Task SendRejectAsync(string channelId, CallRejectPayload reject, CancellationToken cancellationToken = default)
        => PublishAsync(channelId, CallSignalCodec.ToJson(reject), cancellationToken);

    /// <summary>Вызываемый занят (§5.10).</summary>
    public Task SendBusyAsync(string channelId, CallBusyPayload busy, CancellationToken cancellationToken = default)
        => PublishAsync(channelId, CallSignalCodec.ToJson(busy), cancellationToken);

    private async Task PublishAsync(string topic, JsonObject body, CancellationToken cancellationToken)
    {
        var envelope = await _authenticator.SignAsync(topic, body, cancellationToken).ConfigureAwait(false);

        await _transport.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Call, topic, envelope),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Подписка на входящие сигналы вызова: некорректные и неподписанные сигналы отбрасываются (§8.6).
    /// Сигналы не забираются из общей очереди транспорта.
    /// </summary>
    public IDisposable Subscribe(Action<CallSignal> handler)
    {
        if (handler is null)
        {
            return new Subscription(() => { });
        }

        return _transport.SubscribeMessages(
            SyncMessageKinds.Call,
            message => _ = DeliverAsync(message, handler));
    }

    private sealed class Subscription : IDisposable
    {
        private readonly Action _dispose;

        public Subscription(Action dispose) => _dispose = dispose;

        public void Dispose() => _dispose();
    }

    /// <summary>Забирает входящие сигналы вызова, отбрасывая некорректные и неподписанные (§8.6).</summary>
    public async Task<IReadOnlyList<CallSignal>> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        var signals = new List<CallSignal>();

        foreach (var message in await _transport.ReceiveMessagesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!string.Equals(message.Kind, SyncMessageKinds.Call, StringComparison.Ordinal))
            {
                continue;
            }

            var signal = await ReadAsync(message, cancellationToken).ConfigureAwait(false);
            if (signal is not null)
            {
                signals.Add(signal);
            }
        }

        return signals;
    }

    private async Task DeliverAsync(SyncMessage message, Action<CallSignal> handler)
    {
        try
        {
            var signal = await ReadAsync(message, CancellationToken.None).ConfigureAwait(false);
            if (signal is not null)
            {
                handler(signal);
            }
        }
        catch (Exception)
        {
            // Повреждённый сигнал отбрасывается: сеть не должна ронять звонок (§8.6).
        }
    }

    private async Task<CallSignal?> ReadAsync(SyncMessage message, CancellationToken cancellationToken)
    {
        // Отправитель известен транспорту: по нему проверяется, что сигнал пришёл
        // от узла сети, а не от постороннего (CA-03).
        var check = await _authenticator.VerifyAsync(
            message.Channel,
            message.Payload,
            cancellationToken,
            message.Sender).ConfigureAwait(false);
        if (!check.Accepted || check.Body is null)
        {
            return null;
        }

        return CallSignalParser.TryParse(check.Body);
    }
}
