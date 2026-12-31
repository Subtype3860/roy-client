using System.Text.Json.Nodes;
using Roy.Core.Limits;

namespace Roy.Core.Calls;

/// <summary>
/// Предложение вызова: идентификатор, слот соединения и SDP (§5.10).
/// Слот по умолчанию — «a»: сигналы без слота остаются совместимыми.
/// </summary>
public sealed record CallOfferPayload(
    string CallId,
    string Sdp,
    string Slot = CallSlots.ToCallee,
    string From = "",
    string To = "",
    string Media = CallMediaKinds.Video,
    string Address = "");

/// <summary>
/// Ответ на вызов: идентификатор, слот соединения и SDP (§5.10).
/// Слот по умолчанию — «a»: сигналы без слота остаются совместимыми.
/// </summary>
public sealed record CallAnswerPayload(
    string CallId,
    string Sdp,
    string Slot = CallSlots.ToCallee,
    string Media = CallMediaKinds.Video);

/// <summary>
/// ICE-кандидат вызова с указанием слота соединения (§5.10).
/// Слот по умолчанию — «a»: сигналы без слота остаются совместимыми.
/// </summary>
public sealed record CallIcePayload(string CallId, string Candidate, string Mid, string Slot = CallSlots.ToCallee);

/// <summary>
/// Завершение звонка локальной стороной (§5.10): собеседник должен освободить ресурсы.
/// </summary>
public sealed record CallHangupPayload(string CallId, string Reason);

/// <summary>
/// Подтверждение завершения звонка (§5.10): вызывающий закрывает соединение.
/// </summary>
public sealed record CallEndedPayload(string CallId);

/// <summary>
/// Отказ вызываемого от вызова (§5.10): звонок не состоится.
/// </summary>
public sealed record CallRejectPayload(string CallId, string Reason);

/// <summary>
/// Вызываемый занят (§5.10): звонок не состоится, освободить канал можно позже.
/// </summary>
public sealed record CallBusyPayload(string CallId, string Reason);

/// <summary>
/// Слоты соединений звонка (§5.10). Двусторонний звонок требует двух соединений:
/// движок поддерживает только одну дорожку видео и одну дорожку звука на соединение,
/// поэтому каждое направление медиа идёт по своему соединению.
/// </summary>
public static class CallSlots
{
    /// <summary>Слот «a»: медиа от вызывающего к вызываемому.</summary>
    public const string ToCallee = "a";

    /// <summary>Слот «b»: медиа от вызываемого к вызывающему.</summary>
    public const string ToCaller = "b";

    /// <summary>Все слоты соединения.</summary>
    public static readonly IReadOnlyList<string> All = [ToCallee, ToCaller];

    /// <summary>Допустим ли слот соединения.</summary>
    public static bool IsValid(string? slot)
        => string.Equals(slot, ToCallee, StringComparison.Ordinal)
            || string.Equals(slot, ToCaller, StringComparison.Ordinal);
}

/// <summary>
/// Разбор и проверка сигналов вызова: лимиты SDP и ICE-кандидата (§4.4),
/// проверка отправителя и защита от повторов — по идентификатору вызова (§5.10).
/// </summary>
public static class CallSignalCodec
{
    public const int MaxCallIdLength = 64;

    /// <summary>Длина причины завершения или отказа (§5.10).</summary>
    public const int MaxReasonLength = 64;

    /// <summary>Длина идентификатора пира в сигнале звонка (§5.10).</summary>
    public const int MaxPeerIdLength = 128;

    /// <summary>Длина адреса пира в сигнале звонка (§8.1).</summary>
    public const int MaxPeerAddressLength = 512;

    public static JsonObject ToJson(CallOfferPayload payload) => new()
    {
        ["action"] = CallSignalParser.ActionOffer,
        ["callId"] = payload.CallId,
        ["sdp"] = payload.Sdp,
        ["slot"] = payload.Slot,
        ["from"] = payload.From,
        ["to"] = payload.To,
        ["media"] = payload.Media,
        ["address"] = payload.Address,
    };

    public static JsonObject ToJson(CallAnswerPayload payload) => new()
    {
        ["action"] = CallSignalParser.ActionAnswer,
        ["callId"] = payload.CallId,
        ["sdp"] = payload.Sdp,
        ["slot"] = payload.Slot,
        ["media"] = payload.Media,
    };

    public static JsonObject ToJson(CallIcePayload payload) => new()
    {
        ["action"] = CallSignalParser.ActionIce,
        ["callId"] = payload.CallId,
        ["candidate"] = payload.Candidate,
        ["mid"] = payload.Mid,
        ["slot"] = payload.Slot,
    };

    public static JsonObject ToJson(CallHangupPayload payload) => new()
    {
        ["action"] = CallSignalParser.ActionHangup,
        ["callId"] = payload.CallId,
        ["reason"] = payload.Reason,
    };

    public static JsonObject ToJson(CallEndedPayload payload) => new()
    {
        ["action"] = CallSignalParser.ActionEnded,
        ["callId"] = payload.CallId,
    };

    public static JsonObject ToJson(CallRejectPayload payload) => new()
    {
        ["action"] = CallSignalParser.ActionReject,
        ["callId"] = payload.CallId,
        ["reason"] = payload.Reason,
    };

    public static JsonObject ToJson(CallBusyPayload payload) => new()
    {
        ["action"] = CallSignalParser.ActionBusy,
        ["callId"] = payload.CallId,
        ["reason"] = payload.Reason,
    };

    public static bool TryReadOffer(JsonObject body, out CallOfferPayload? payload, out string? error)
    {
        payload = null;
        var callId = body["callId"]?.GetValue<string>() ?? string.Empty;
        var sdp = body["sdp"]?.GetValue<string>() ?? string.Empty;

        if (!TryValidateCallId(callId, out error))
        {
            return false;
        }

        if (!TryValidateSdp(sdp, out error))
        {
            return false;
        }

        if (!TryValidateSlot(body["slot"]?.GetValue<string>(), out error))
        {
            return false;
        }

        var from = body["from"]?.GetValue<string>() ?? string.Empty;
        var to = body["to"]?.GetValue<string>() ?? string.Empty;
        var address = body["address"]?.GetValue<string>() ?? string.Empty;
        var media = body["media"]?.GetValue<string>();

        if (!TryValidatePeerId(from, out error))
        {
            return false;
        }

        if (!TryValidatePeerId(to, out error))
        {
            return false;
        }

        if (!TryValidateAddress(address, out error))
        {
            return false;
        }

        if (media is not null && !TryValidateMedia(media, out error))
        {
            return false;
        }

        payload = new CallOfferPayload(
            callId,
            sdp,
            SlotOf(body["slot"]?.GetValue<string>()),
            from,
            to,
            media is null ? CallMediaKinds.Video : CallMediaKinds.Normalize(media),
            address);
        error = null;
        return true;
    }

    public static bool TryReadAnswer(JsonObject body, out CallAnswerPayload? payload, out string? error)
    {
        payload = null;
        var callId = body["callId"]?.GetValue<string>() ?? string.Empty;
        var sdp = body["sdp"]?.GetValue<string>() ?? string.Empty;

        if (!TryValidateCallId(callId, out error))
        {
            return false;
        }

        if (!TryValidateSdp(sdp, out error))
        {
            return false;
        }

        if (!TryValidateSlot(body["slot"]?.GetValue<string>(), out error))
        {
            return false;
        }

        var media = body["media"]?.GetValue<string>();

        if (media is not null && !TryValidateMedia(media, out error))
        {
            return false;
        }

        payload = new CallAnswerPayload(
            callId,
            sdp,
            SlotOf(body["slot"]?.GetValue<string>()),
            media is null ? CallMediaKinds.Video : CallMediaKinds.Normalize(media));
        error = null;
        return true;
    }

    public static bool TryReadIce(JsonObject body, out CallIcePayload? payload, out string? error)
    {
        payload = null;
        var callId = body["callId"]?.GetValue<string>() ?? string.Empty;
        var candidate = body["candidate"]?.GetValue<string>() ?? string.Empty;
        var mid = body["mid"]?.GetValue<string>() ?? string.Empty;

        if (!TryValidateCallId(callId, out error))
        {
            return false;
        }

        if (!TryValidateCandidate(candidate, out error))
        {
            return false;
        }

        if (mid.Length > 32)
        {
            error = "Идентификатор потока слишком длинный.";
            return false;
        }

        if (!TryValidateSlot(body["slot"]?.GetValue<string>(), out error))
        {
            return false;
        }

        payload = new CallIcePayload(callId, candidate, mid, SlotOf(body["slot"]?.GetValue<string>()));
        error = null;
        return true;
    }

    /// <summary>Разбор сигнала завершения звонка (§5.10).</summary>
    public static bool TryReadHangup(JsonObject body, out CallHangupPayload? payload, out string? error)
    {
        payload = null;
        var callId = body["callId"]?.GetValue<string>() ?? string.Empty;
        var reason = body["reason"]?.GetValue<string>() ?? string.Empty;

        if (!TryValidateCallId(callId, out error))
        {
            return false;
        }

        if (!TryValidateReason(reason, out error))
        {
            return false;
        }

        payload = new CallHangupPayload(callId, reason);
        error = null;
        return true;
    }

    /// <summary>Разбор подтверждения завершения звонка (§5.10).</summary>
    public static bool TryReadEnded(JsonObject body, out CallEndedPayload? payload, out string? error)
    {
        payload = null;
        var callId = body["callId"]?.GetValue<string>() ?? string.Empty;

        if (!TryValidateCallId(callId, out error))
        {
            return false;
        }

        payload = new CallEndedPayload(callId);
        error = null;
        return true;
    }

    /// <summary>Разбор отказа от вызова (§5.10).</summary>
    public static bool TryReadReject(JsonObject body, out CallRejectPayload? payload, out string? error)
    {
        payload = null;
        var callId = body["callId"]?.GetValue<string>() ?? string.Empty;
        var reason = body["reason"]?.GetValue<string>() ?? string.Empty;

        if (!TryValidateCallId(callId, out error))
        {
            return false;
        }

        if (!TryValidateReason(reason, out error))
        {
            return false;
        }

        payload = new CallRejectPayload(callId, reason);
        error = null;
        return true;
    }

    /// <summary>Разбор сигнала «вызываемый занят» (§5.10).</summary>
    public static bool TryReadBusy(JsonObject body, out CallBusyPayload? payload, out string? error)
    {
        payload = null;
        var callId = body["callId"]?.GetValue<string>() ?? string.Empty;
        var reason = body["reason"]?.GetValue<string>() ?? string.Empty;

        if (!TryValidateCallId(callId, out error))
        {
            return false;
        }

        if (!TryValidateReason(reason, out error))
        {
            return false;
        }

        payload = new CallBusyPayload(callId, reason);
        error = null;
        return true;
    }

    /// <summary>Проверка идентификатора вызова: длина и допустимые символы.</summary>
    public static bool TryValidateCallId(string callId, out string? error)
    {
        if (string.IsNullOrWhiteSpace(callId))
        {
            error = "Отсутствует идентификатор вызова.";
            return false;
        }

        if (callId.Length > MaxCallIdLength)
        {
            error = $"Идентификатор вызова длиннее {MaxCallIdLength} символов.";
            return false;
        }

        foreach (var c in callId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                error = "Идентификатор вызова содержит недопустимые символы.";
                return false;
            }
        }

        error = null;
        return true;
    }

    /// <summary>Проверка слота соединения: допустимы только «a» и «b» (§5.10).</summary>
    public static bool TryValidateSlot(string? slot, out string? error)
    {
        if (slot is null || slot.Length == 0)
        {
            // Слот не указан — принимается первый: так сигналы остаются совместимыми.
            error = null;
            return true;
        }

        if (!CallSlots.IsValid(slot))
        {
            error = "Неизвестный слот соединения звонка.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>Слот сигнала: отсутствующий слот означает первый.</summary>
    public static string SlotOf(string? slot)
        => string.IsNullOrEmpty(slot) ? CallSlots.ToCallee : slot;

    /// <summary>Проверка идентификатора пира: длина и допустимые символы (§5.10).</summary>
    public static bool TryValidatePeerId(string peerId, out string? error)
    {
        if (peerId.Length > MaxPeerIdLength)
        {
            error = $"Идентификатор пира длиннее {MaxPeerIdLength} символов.";
            return false;
        }

        foreach (var c in peerId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_' && c != '.')
            {
                error = "Идентификатор пира содержит недопустимые символы.";
                return false;
            }
        }

        error = null;
        return true;
    }

    /// <summary>Проверка адреса пира: длина и отсутствие пробелов (§8.1).</summary>
    public static bool TryValidateAddress(string address, out string? error)
    {
        if (address.Length > MaxPeerAddressLength)
        {
            error = $"Адрес пира длиннее {MaxPeerAddressLength} символов.";
            return false;
        }

        foreach (var c in address)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                error = "Адрес пира содержит недопустимые символы.";
                return false;
            }
        }

        error = null;
        return true;
    }

    /// <summary>Проверка вида медиа: video или audio (CA-01).</summary>
    public static bool TryValidateMedia(string media, out string? error)
    {
        if (!CallMediaKinds.IsValid(media))
        {
            error = "Неизвестный вид медиа в звонке.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>Проверка SDP: непустой и не больше 64 КБ (§4.4).</summary>
    public static bool TryValidateSdp(string sdp, out string? error)
    {
        if (string.IsNullOrWhiteSpace(sdp))
        {
            error = "Пустой SDP отклоняется (§8.6).";
            return false;
        }

        var bytes = System.Text.Encoding.UTF8.GetByteCount(sdp);
        if (bytes > ProtocolLimits.MaxSdpBytes)
        {
            error = $"SDP больше {ProtocolLimits.MaxSdpBytes / 1024} КБ (§4.4).";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>Проверка ICE-кандидата: непустой и не больше 2 КБ (§4.4).</summary>
    public static bool TryValidateCandidate(string candidate, out string? error)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            error = "Пустой ICE-кандидат отклоняется (§8.6).";
            return false;
        }

        var bytes = System.Text.Encoding.UTF8.GetByteCount(candidate);
        if (bytes > ProtocolLimits.MaxIceCandidateBytes)
        {
            error = $"ICE-кандидат больше {ProtocolLimits.MaxIceCandidateBytes / 1024} КБ (§4.4).";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>Проверка причины: короткая строка без управляющих символов (§5.10).</summary>
    public static bool TryValidateReason(string reason, out string? error)
    {
        if (reason.Length > MaxReasonLength)
        {
            error = $"Причина завершения длиннее {MaxReasonLength} символов.";
            return false;
        }

        foreach (var c in reason)
        {
            if (char.IsControl(c))
            {
                error = "Причина завершения содержит управляющие символы.";
                return false;
            }
        }

        error = null;
        return true;
    }
}
