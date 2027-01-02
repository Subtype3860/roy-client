namespace Roy.Core.Calls;

/// <summary>Состояния вызова (§5.10).</summary>
public enum CallState
{
    Idle,
    OutgoingRinging,
    IncomingRinging,
    Connecting,
    Active,
    Ended,
    Rejected,
    Busy,
    Missed,
    Failed,
}

/// <summary>Источник завершения звонка (§5.10).</summary>
public enum CallTermination
{
    /// <summary>Звонок не завершён.</summary>
    None,

    /// <summary>Звонок завершила локальная сторона (call.hangup, call.reject, call.busy).</summary>
    Local,

    /// <summary>Звонок завершил собеседник (call.hangup, call.reject, call.busy).</summary>
    Remote,
}

/// <summary>
/// Машина состояний вызова 1:1 (§5.10):
/// idle → outgoing_ringing → connecting → active → ended,
/// incoming_ringing → rejected / busy / missed / failed.
/// </summary>
public sealed class CallSession
{
    private static readonly Dictionary<CallState, CallState[]> Allowed = new()
    {
        [CallState.Idle] = [CallState.OutgoingRinging, CallState.IncomingRinging],
        [CallState.OutgoingRinging] = [CallState.Connecting, CallState.Busy, CallState.Rejected, CallState.Ended, CallState.Failed],
        [CallState.IncomingRinging] = [CallState.Connecting, CallState.Rejected, CallState.Busy, CallState.Missed, CallState.Failed, CallState.Ended],
        [CallState.Connecting] = [CallState.Active, CallState.Failed, CallState.Ended],
        [CallState.Active] = [CallState.Ended, CallState.Failed],
        [CallState.Ended] = [],
        [CallState.Rejected] = [],
        [CallState.Busy] = [],
        [CallState.Missed] = [],
        [CallState.Failed] = [],
    };

    public CallSession(string callId, bool outgoing)
    {
        if (string.IsNullOrWhiteSpace(callId))
        {
            throw new ArgumentException("Идентификатор вызова обязателен.", nameof(callId));
        }

        CallId = callId;
        Outgoing = outgoing;
    }

    public string CallId { get; }

    public bool Outgoing { get; }

    public CallState State { get; private set; } = CallState.Idle;

    /// <summary>Кто завершил звонок: локальная сторона или собеседник (§5.10).</summary>
    public CallTermination Termination { get; private set; } = CallTermination.None;

    public bool IsTerminal => State is CallState.Ended
        or CallState.Rejected
        or CallState.Busy
        or CallState.Missed
        or CallState.Failed;

    /// <summary>Разрешён ли переход в новое состояние.</summary>
    public static bool CanTransition(CallState from, CallState to)
        => Allowed.TryGetValue(from, out var next) && next.Contains(to);

    /// <summary>Выполняет переход; при запрещённом переходе состояние не меняется.</summary>
    public bool TryTransition(CallState next)
    {
        if (!CanTransition(State, next))
        {
            return false;
        }

        State = next;
        return true;
    }

    /// <summary>Начало вызова: звонящий переходит в outgoing_ringing, принимающий — в incoming_ringing.</summary>
    public bool Ring() => TryTransition(Outgoing ? CallState.OutgoingRinging : CallState.IncomingRinging);

    /// <summary>Согласование сигналов: вызов переходит в connecting.</summary>
    public bool Accept() => TryTransition(CallState.Connecting);

    /// <summary>Медиапоток пошёл: звонок активен.</summary>
    public bool Connect() => TryTransition(CallState.Active);

    /// <summary>Отказ вызываемого: сигнал call.reject (§5.10).</summary>
    public bool Reject()
    {
        if (!TryTransition(CallState.Rejected))
        {
            return false;
        }

        Termination = CallTermination.Local;
        return true;
    }

    /// <summary>Вызываемый занят: сигнал call.busy (§5.10).</summary>
    public bool Busy()
    {
        if (!TryTransition(CallState.Busy))
        {
            return false;
        }

        Termination = CallTermination.Local;
        return true;
    }

    /// <summary>Пропущенный вызов.</summary>
    public bool Miss() => TryTransition(CallState.Missed);

    /// <summary>Ошибка соединения.</summary>
    public bool Fail() => TryTransition(CallState.Failed);

    /// <summary>Завершение звонка локальной стороной: сигнал call.hangup (§5.10).</summary>
    public bool Hangup()
    {
        if (!TryTransition(CallState.Ended))
        {
            return false;
        }

        Termination = CallTermination.Local;
        return true;
    }

    /// <summary>
    /// Завершение звонка собеседником: входящий сигнал call.hangup (§5.10).
    /// Если вызов не был принят, звонок считается пропущенным (CA-06).
    /// </summary>
    public bool RemoteHangup()
    {
        var next = State == CallState.IncomingRinging ? CallState.Missed : CallState.Ended;

        if (!TryTransition(next))
        {
            return false;
        }

        Termination = CallTermination.Remote;
        return true;
    }

    /// <summary>Отказ собеседника: входящий сигнал call.reject (§5.10).</summary>
    public bool RemoteReject()
    {
        if (!TryTransition(CallState.Rejected))
        {
            return false;
        }

        Termination = CallTermination.Remote;
        return true;
    }

    /// <summary>Собеседник занят: входящий сигнал call.busy (§5.10).</summary>
    public bool RemoteBusy()
    {
        if (!TryTransition(CallState.Busy))
        {
            return false;
        }

        Termination = CallTermination.Remote;
        return true;
    }

    /// <summary>
    /// Подтверждение завершения звонка: входящий сигнал call.ended (§5.10).
    /// Если вызов не был принят, звонок считается пропущенным (CA-06): вызывающий
    /// завершил разговор, которого не было.
    /// </summary>
    public bool ConfirmEnded()
    {
        if (State == CallState.Ended)
        {
            return true;
        }

        var next = State == CallState.IncomingRinging ? CallState.Missed : CallState.Ended;

        return TryTransition(next);
    }
}
