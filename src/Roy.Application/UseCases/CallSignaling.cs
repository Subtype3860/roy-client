using Roy.Application.Abstractions;
using Roy.Core.Calls;

namespace Roy.Application.UseCases;

/// <summary>
/// Сигналинг звонка 1:1 (§5.10): предложение, ответ, ICE-кандидаты, отказ, занятость
/// и сигналы завершения (call.hangup / call.ended) идут по существующему P2P-каналу.
/// Сигналы проверяются по лимитам §4.4, неизвестные и превышающие лимиты отбрасываются (§8.6).
/// </summary>
public sealed class CallSignaling
{
    private readonly INetworkSyncTransport _transport;

    public CallSignaling(INetworkSyncTransport transport) => _transport = transport;

    public Task SendOfferAsync(string channelId, CallOfferPayload offer, CancellationToken cancellationToken = default)
        => _transport.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Call, channelId, CallSignalCodec.ToJson(offer)),
            cancellationToken);

    public Task SendAnswerAsync(string channelId, CallAnswerPayload answer, CancellationToken cancellationToken = default)
        => _transport.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Call, channelId, CallSignalCodec.ToJson(answer)),
            cancellationToken);

    public Task SendIceAsync(string channelId, CallIcePayload candidate, CancellationToken cancellationToken = default)
        => _transport.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Call, channelId, CallSignalCodec.ToJson(candidate)),
            cancellationToken);

    /// <summary>Сообщение о завершении звонка локальной стороной (§5.10).</summary>
    public Task SendHangupAsync(string channelId, CallHangupPayload hangup, CancellationToken cancellationToken = default)
        => _transport.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Call, channelId, CallSignalCodec.ToJson(hangup)),
            cancellationToken);

    /// <summary>Подтверждение завершения звонка (§5.10).</summary>
    public Task SendEndedAsync(string channelId, CallEndedPayload ended, CancellationToken cancellationToken = default)
        => _transport.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Call, channelId, CallSignalCodec.ToJson(ended)),
            cancellationToken);

    /// <summary>Отказ от вызова (§5.10).</summary>
    public Task SendRejectAsync(string channelId, CallRejectPayload reject, CancellationToken cancellationToken = default)
        => _transport.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Call, channelId, CallSignalCodec.ToJson(reject)),
            cancellationToken);

    /// <summary>Вызываемый занят (§5.10).</summary>
    public Task SendBusyAsync(string channelId, CallBusyPayload busy, CancellationToken cancellationToken = default)
        => _transport.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Call, channelId, CallSignalCodec.ToJson(busy)),
            cancellationToken);

    /// <summary>
    /// Подписка на входящие сигналы вызова: некорректные сигналы отбрасываются (§8.6).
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
            message =>
            {
                var signal = CallSignalParser.TryParse(message.Payload);
                if (signal is not null)
                {
                    handler(signal);
                }
            });
    }

    private sealed class Subscription : IDisposable
    {
        private readonly Action _dispose;

        public Subscription(Action dispose) => _dispose = dispose;

        public void Dispose() => _dispose();
    }

    /// <summary>Забирает входящие сигналы вызова, отбрасывая некорректные (§8.6).</summary>
    public async Task<IReadOnlyList<CallSignal>> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        var signals = new List<CallSignal>();

        foreach (var message in await _transport.ReceiveMessagesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!string.Equals(message.Kind, SyncMessageKinds.Call, StringComparison.Ordinal))
            {
                continue;
            }

            var signal = CallSignalParser.TryParse(message.Payload);
            if (signal is not null)
            {
                signals.Add(signal);
            }
        }

        return signals;
    }
}
