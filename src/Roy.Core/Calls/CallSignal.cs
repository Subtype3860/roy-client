using System.Text.Json.Nodes;
using Roy.Core.Protocol;

namespace Roy.Core.Calls;

/// <summary>Разобранный сигнал вызова.</summary>
public abstract record CallSignal;

/// <summary>Предложение вызова.</summary>
public sealed record CallOfferSignal(CallOfferPayload Payload) : CallSignal;

/// <summary>Ответ на вызов.</summary>
public sealed record CallAnswerSignal(CallAnswerPayload Payload) : CallSignal;

/// <summary>ICE-кандидат вызова.</summary>
public sealed record CallIceSignal(CallIcePayload Payload) : CallSignal;

/// <summary>Завершение звонка локальной стороной (§5.10).</summary>
public sealed record CallHangupSignal(CallHangupPayload Payload) : CallSignal;

/// <summary>Подтверждение завершения звонка (§5.10).</summary>
public sealed record CallEndedSignal(CallEndedPayload Payload) : CallSignal;

/// <summary>Отказ вызываемого от вызова (§5.10).</summary>
public sealed record CallRejectSignal(CallRejectPayload Payload) : CallSignal;

/// <summary>Вызываемый занят (§5.10).</summary>
public sealed record CallBusySignal(CallBusyPayload Payload) : CallSignal;

/// <summary>Разбор входящих сигналов вызова: неизвестное или превышающее лимиты отбрасывается (§8.6).</summary>
public static class CallSignalParser
{
    public const string ActionOffer = "offer";

    public const string ActionAnswer = "answer";

    public const string ActionIce = "ice";

    public const string ActionHangup = "hangup";

    public const string ActionEnded = "ended";

    public const string ActionReject = "reject";

    public const string ActionBusy = "busy";

    public static CallSignal? TryParse(JsonObject body)
    {
        var action = JsonRead.String(body, "action");

        switch (action)
        {
            case ActionOffer:
                return CallSignalCodec.TryReadOffer(body, out var offer, out _) && offer is not null
                    ? new CallOfferSignal(offer)
                    : null;

            case ActionAnswer:
                return CallSignalCodec.TryReadAnswer(body, out var answer, out _) && answer is not null
                    ? new CallAnswerSignal(answer)
                    : null;

            case ActionIce:
                return CallSignalCodec.TryReadIce(body, out var ice, out _) && ice is not null
                    ? new CallIceSignal(ice)
                    : null;

            case ActionHangup:
                return CallSignalCodec.TryReadHangup(body, out var hangup, out _) && hangup is not null
                    ? new CallHangupSignal(hangup)
                    : null;

            case ActionEnded:
                return CallSignalCodec.TryReadEnded(body, out var ended, out _) && ended is not null
                    ? new CallEndedSignal(ended)
                    : null;

            case ActionReject:
                return CallSignalCodec.TryReadReject(body, out var reject, out _) && reject is not null
                    ? new CallRejectSignal(reject)
                    : null;

            case ActionBusy:
                return CallSignalCodec.TryReadBusy(body, out var busy, out _) && busy is not null
                    ? new CallBusySignal(busy)
                    : null;

            default:
                return null;
        }
    }
}
