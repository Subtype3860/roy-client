namespace Roy.Application.Abstractions;

/// <summary>
/// Проверка WebRTC-стека и модуля захвата на устройстве (PoC этапа 0, §4.2, §5.10):
/// захват кадра → кодирование VP9 + Opus → защищённое соединение → запись WebM.
/// </summary>
public interface ICallMediaService
{
    Task<CallMediaProbeResult> RunLocalProbeAsync(CancellationToken cancellationToken = default);
}

/// <summary>Результат локальной проверки звонка.</summary>
public sealed record CallMediaProbeResult(
    bool Ok,
    string? Error,
    bool Connected,
    bool Secure,
    int FramesSent,
    int FramesReceived,
    string VideoCodec,
    string AudioCodec,
    int Width,
    int Height,
    long RecordedBytes,
    string? RecordedNote);

/// <summary>Роль экземпляра в сетевом звонке 1:1 (§5.10).</summary>
public enum CallScenarioRole
{
    /// <summary>Вызывающий: создаёт предложение и отправляет видео и звук.</summary>
    Caller,

    /// <summary>Вызываемый: отвечает, принимает поток и пишет запись принятого WebM.</summary>
    Callee,
}

/// <summary>Ответ вызываемого на входящий вызов (§5.10).</summary>
public enum CallResponseMode
{
    /// <summary>Вызов принят: вызываемый отвечает и принимает медиа.</summary>
    Answer,

    /// <summary>Вызов отклонён: в сеть уходит сигнал call.reject.</summary>
    Reject,

    /// <summary>Вызываемый занят: в сеть уходит сигнал call.busy.</summary>
    Busy,
}

/// <summary>
/// Параметры сетевого звонка 1:1: сигналинг идёт по P2P-каналу, медиа — по WebRTC (§5.10).
/// </summary>
public sealed record NetworkCallRequest(
    CallScenarioRole Role,
    CallResponseMode ResponseMode,
    string ChannelId,
    string PeerId,
    int Width,
    int Height,
    int FrameRate,
    int DurationSeconds,
    int TimeoutSeconds,
    string? WebmPath);

/// <summary>
/// Отчёт о сетевом звонке: что реально прошло между двумя экземплярами приложения (§5.10).
/// </summary>
public sealed record NetworkCallReport(
    CallScenarioRole Role,
    CallResponseMode ResponseMode,
    string PeerId,
    string ListenAddress,
    string ChannelId,
    bool Connected,
    int SlotsConnected,
    bool Secure,
    int OffersSent,
    int AnswersSent,
    int IceCandidatesSent,
    int SignalsReceived,
    int VideoFramesSent,
    int VideoFramesReceived,
    int AudioPacketsSent,
    int AudioPacketsReceived,
    int VideoFramesDecoded,
    int AudioPacketsDecoded,
    string? DecodeError,
    int FirstFrameBytes,
    int HangupsSent,
    int EndsSent,
    bool HangupReceived,
    bool EndedReceived,
    bool RejectSent,
    bool RejectReceived,
    bool BusySent,
    bool BusyReceived,
    string? TerminalReason,
    string CallState,
    string TerminationSource,
    string VideoCodec,
    string AudioCodec,
    int Width,
    int Height,
    long WebmBytes,
    bool WebmAccepted,
    string? WebmError,
    string? WebmPath,
    string? Error)
{
    /// <summary>
    /// Медиа передано в обоих направлениях: и отправлено, и принято (§5.10).
    /// Звонок двусторонний, если видео и звук идут в обе стороны.
    /// </summary>
    public bool MediaTransferred => VideoFramesSent > 0
        && VideoFramesReceived > 0
        && AudioPacketsSent > 0
        && AudioPacketsReceived > 0;

    /// <summary>
    /// Звонок завершён штатно: сторона, инициировавшая завершение, получила подтверждение,
    /// а вторая приняла сигнал завершения (§5.10).
    /// </summary>
    public bool CallTerminated => Role == CallScenarioRole.Caller ? EndedReceived : HangupReceived;

    /// <summary>
    /// Отказ или занятость подтверждены второй стороной: у вызываемого отправлен сигнал,
    /// у вызывающего принят, и вызов перешёл в соответствующее терминальное состояние (§5.10).
    /// </summary>
    public bool RefusalConfirmed => Role == CallScenarioRole.Caller
        ? (RejectReceived && CallState == nameof(Roy.Core.Calls.CallState.Rejected))
            || (BusyReceived && CallState == nameof(Roy.Core.Calls.CallState.Busy))
        : (RejectSent && CallState == nameof(Roy.Core.Calls.CallState.Rejected))
            || (BusySent && CallState == nameof(Roy.Core.Calls.CallState.Busy));

    /// <summary>
    /// Успех прогона: для принятого вызова — оба соединения (слоты «a» и «b»),
    /// DTLS-SRTP, медиа в обоих направлениях, штатное завершение и принятая
    /// валидатором запись; для отказа и занятости — подтверждённый отказ
    /// в терминальном состоянии (§5.10, §5.8).
    /// </summary>
    public bool Ok => Error is null
        && (ResponseMode == CallResponseMode.Answer
            ? Connected
                && SlotsConnected == 2
                && Secure
                && MediaTransferred
                && CallTerminated
                && WebmAccepted
            : RefusalConfirmed);
}

/// <summary>
/// Сетевой звонок 1:1 между двумя экземплярами приложения: сигналинг — по существующему
/// P2P-каналу, медиа — напрямую по WebRTC с DTLS-SRTP (§5.10).
/// </summary>
public interface INetworkCallService
{
    Task<NetworkCallReport> RunAsync(NetworkCallRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Источник настроек ICE для звонка (CA-05): адреса STUN/TURN и режим релея.
/// Сервис звонка читает их перед каждым звонком, поэтому новая настройка
/// применяется без перезапуска приложения.
/// </summary>
public interface ICallIceProvider
{
    /// <summary>Настройки ICE, действующие для следующего звонка.</summary>
    Roy.Core.Calls.CallIceSettings Current { get; }
}
