using Roy.Core.Calls;

namespace Roy.Application.Abstractions;

/// <summary>
/// Собеседник для звонка: идентификатор пира в сети, имя, роль в канале и адрес входа.
/// Адрес самодостаточен и позволяет подключиться к пиру без инвайта (§8.1).
/// </summary>
public sealed record CallPeerInfo(
    string PeerId,
    string Name,
    string Role,
    string Multiaddress,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Каталог пиров для звонков: локальный список известных собеседников.
/// Пир попадает в каталог из инвайта или из входящего предложения звонка.
/// </summary>
public interface IPeerDirectory
{
    /// <summary>Сохраняет или обновляет пира.</summary>
    Task SavePeerAsync(CallPeerInfo peer, CancellationToken cancellationToken = default);

    /// <summary>Известные пиры, свежие — первыми.</summary>
    Task<IReadOnlyList<CallPeerInfo>> ListPeersAsync(CancellationToken cancellationToken = default);

    /// <summary>Удаляет пира из каталога.</summary>
    Task RemovePeerAsync(string peerId, CancellationToken cancellationToken = default);
}

/// <summary>Запись журнала звонков: направление, вид медиа, длительность и статус (CA-09).</summary>
public sealed record CallHistoryEntry(
    string CallId,
    bool Outgoing,
    string Media,
    int DurationSeconds,
    string Status,
    string PeerName,
    DateTimeOffset StartedAt)
{
    /// <summary>Время записи в местном часовом поясе.</summary>
    public string TimeText => StartedAt.ToLocalTime().ToString("HH:mm");

    /// <summary>Подпись записи журнала для интерфейса.</summary>
    public string Summary
        => $"{(Outgoing ? "Исходящий" : "Входящий")} · "
            + $"{(Media == CallMediaKinds.Video ? "видео" : "звук")} · "
            + $"{DurationSeconds} с · {CallStateNames.Describe(Status)}";
}

/// <summary>Локальный журнал звонков (CA-09).</summary>
public interface ICallHistoryStore
{
    /// <summary>Добавляет запись о звонке.</summary>
    Task AddAsync(CallHistoryEntry entry, CancellationToken cancellationToken = default);

    /// <summary>Записи журнала, свежие — первыми.</summary>
    Task<IReadOnlyList<CallHistoryEntry>> ListAsync(CancellationToken cancellationToken = default);
}

/// <summary>Видеокадр звонка: пиксели BGRA, плотно, сверху вниз.</summary>
public sealed record CallVideoFrame(byte[] Pixels, int Width, int Height, long TimestampMs);

/// <summary>Состояние звонка для интерфейса (экраны 11–12, §9.2).</summary>
public sealed record CallUiStatus(
    string CallId,
    CallState State,
    bool Outgoing,
    string PeerName,
    string PeerRole,
    bool Video,
    bool MicrophoneEnabled,
    bool CameraEnabled,
    bool SpeakerEnabled,
    bool RemoteVideo,
    int DurationSeconds,
    string Quality,
    bool Encrypted,
    string? Error)
{
    /// <summary>Пустое состояние: звонка нет.</summary>
    public static CallUiStatus Idle { get; } = new(
        string.Empty,
        CallState.Idle,
        false,
        string.Empty,
        string.Empty,
        true,
        true,
        true,
        true,
        false,
        0,
        string.Empty,
        true,
        null);
}

/// <summary>Входящий вызов: от кого, с каким видом медиа (CA-01).</summary>
public sealed record CallIncomingRequest(
    string CallId,
    string PeerId,
    string PeerName,
    string PeerRole,
    bool Video,
    DateTimeOffset At);

/// <summary>
/// Продуктовый звонок 1:1 для интерфейса (§5.10): выбор собеседника, входящий вызов,
/// микрофон и камера, отрисовка видео собеседника, управление звонком.
/// Медиа двустороннее: два соединения, по одному на каждое направление.
/// </summary>
public interface ICallService
{
    /// <summary>Изменилось состояние звонка.</summary>
    event Action<CallUiStatus>? StatusChanged;

    /// <summary>Принят видеокадр собеседника.</summary>
    event Action<CallVideoFrame>? RemoteVideoReceived;

    /// <summary>Захвачен собственный кадр — локальное превью.</summary>
    event Action<CallVideoFrame>? LocalVideoCaptured;

    /// <summary>Входящий вызов: интерфейс показывает экран 11 (§9.2).</summary>
    event Action<CallIncomingRequest>? IncomingCall;

    /// <summary>Текущее состояние звонка.</summary>
    CallUiStatus Status { get; }

    /// <summary>Идентификатор пира устройства в сети.</summary>
    string LocalPeerId { get; }

    /// <summary>
    /// Готовит приём звонков: подписка на свой входящий топик и ожидание предложений.
    /// Вызывается один раз при запуске приложения.
    /// </summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>Звонит выбранному собеседнику (CA-01).</summary>
    Task<bool> StartCallAsync(CallPeerInfo peer, bool video, CancellationToken cancellationToken = default);

    /// <summary>Принимает входящий вызов с видео или только со звуком (CA-01).</summary>
    Task<bool> AcceptCallAsync(string callId, bool video, CancellationToken cancellationToken = default);

    /// <summary>Отклоняет входящий вызов.</summary>
    Task RejectCallAsync(string callId, CancellationToken cancellationToken = default);

    /// <summary>Завершает звонок и освобождает камеру, микрофон и аудиофокус (CA-08).</summary>
    Task EndCallAsync(string callId, CancellationToken cancellationToken = default);

    /// <summary>Включает или выключает микрофон (CA-07).</summary>
    void SetMicrophoneEnabled(bool enabled);

    /// <summary>Включает или выключает камеру (CA-07).</summary>
    void SetCameraEnabled(bool enabled);

    /// <summary>Включает или выключает звук собеседника (CA-07).</summary>
    void SetSpeakerEnabled(bool enabled);

    /// <summary>Поворачивает локальное видео на 90 градусов (CA-07).</summary>
    void RotateCamera();
}
