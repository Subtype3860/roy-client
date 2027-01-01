namespace Roy.Core.Calls;

/// <summary>
/// Состояние медиасоединения звонка (§5.10). Отличается от состояния сессии:
/// сессия описывает переговоры, соединение — медиапоток между пирами.
/// </summary>
public enum CallLinkState
{
    /// <summary>Согласование соединения идёт (ICE).</summary>
    Connecting,

    /// <summary>Медиапоток установлен.</summary>
    Connected,

    /// <summary>Соединение потеряно: сеть пропала или пир исчез.</summary>
    Disconnected,

    /// <summary>Согласование не удалось: нет маршрута к пиру.</summary>
    Failed,

    /// <summary>Соединение закрыто.</summary>
    Closed,
}

/// <summary>
/// Восстановление звонка после обрыва соединения (AC-14): звонок, медиапоток которого
/// развалился, обязан завершиться, а камера, микрофон и звук — освободиться.
/// Пока идут переговоры (звонок ещё не принят), обрыв медиасоединения звонок не
/// завершает: сигнализация идёт другим путём, и звонок может состояться.
/// </summary>
public static class CallRecovery
{
    /// <summary>Нужно ли завершать звонок при таком состоянии соединения.</summary>
    public static bool ShouldFinish(CallState state, CallLinkState link)
    {
        // Пока идут переговоры (звонок ещё не принят), обрыв медиасоединения звонок
        // не завершает: сигнализация идёт другим путём, и звонок может состояться.
        // Неотвеченный вызов завершается по времени ожидания (§5.10).
        if (state is not (CallState.Connecting or CallState.Active))
        {
            return false;
        }

        // Медиапоток развалился во время разговора: звонок завершается.
        return link is CallLinkState.Disconnected or CallLinkState.Failed or CallLinkState.Closed;
    }

    /// <summary>Причина обрыва для интерфейса и журнала (AC-14, ST-03).</summary>
    public static string Describe(CallLinkState link) => link switch
    {
        CallLinkState.Failed => "Связь не установлена: нет маршрута к собеседнику.",
        CallLinkState.Disconnected => "Соединение с собеседником прервано.",
        CallLinkState.Closed => "Соединение закрыто.",
        _ => string.Empty,
    };
}

/// <summary>
/// Человекочитаемые названия состояний звонка: журнал и интерфейс показывают
/// их по-русски, а не имена перечислений (AC-09).
/// </summary>
public static class CallStateNames
{
    /// <summary>Название состояния звонка для интерфейса.</summary>
    public static string Describe(string state) => state switch
    {
        nameof(CallState.OutgoingRinging) => "вызов",
        nameof(CallState.IncomingRinging) => "входящий вызов",
        nameof(CallState.Connecting) => "соединение",
        nameof(CallState.Active) => "соединён",
        nameof(CallState.Ended) => "завершён",
        nameof(CallState.Rejected) => "отклонён",
        nameof(CallState.Busy) => "занято",
        nameof(CallState.Missed) => "пропущен",
        nameof(CallState.Failed) => "не состоялся",
        _ => "завершён",
    };
}
