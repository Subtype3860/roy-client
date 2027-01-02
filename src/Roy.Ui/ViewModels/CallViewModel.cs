using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Platform.Abstractions;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Экран звонка 1:1 (экраны 11–12, §9.2): выбор собеседника, входящий вызов с тремя
/// действиями, видео собеседника, локальное превью, таймер, качество и управление
/// звонком (CA-01, CA-07, CA-09).
/// </summary>
public sealed partial class CallViewModel : ViewModelBase, IDisposable
{
    /// <summary>Интервал отрисовки видео собеседника: 12 кадров в секунду.</summary>
    private const long RemoteRenderIntervalTicks = 83_333_333L;

    /// <summary>Интервал отрисовки локального превью: 6 кадров в секунду.</summary>
    private const long LocalRenderIntervalTicks = 166_666_666L;

    private readonly ICallService _calls;
    private readonly IPeerDirectory _peers;
    private readonly ICallHistoryStore _history;
    private readonly ISystemNotifier? _notifier;
    private readonly CallSettingsService? _settings;
    private readonly BackgroundMode? _background;
    private bool _applyingSettings;

    private long _lastRemoteRenderTicks;
    private long _lastLocalRenderTicks;
    private bool _disposed;

    public CallViewModel(
        ICallService calls,
        IPeerDirectory peers,
        ICallHistoryStore history,
        ICameraCapture? camera = null,
        IMicrophoneCapture? microphone = null,
        ISystemNotifier? notifier = null,
        CallSettingsService? settings = null,
        BackgroundMode? background = null)
    {
        _calls = calls;
        _peers = peers;
        _history = history;
        Camera = camera;
        Microphone = microphone;
        _notifier = notifier;
        _settings = settings;
        _background = background;

        _calls.StatusChanged += OnCallStatusChanged;
        _calls.RemoteVideoReceived += OnRemoteVideo;
        _calls.LocalVideoCaptured += OnLocalVideo;
        _calls.IncomingCall += OnIncomingCall;
    }

    /// <summary>Известные собеседники: из инвайтов и входящих звонков.</summary>
    public ObservableCollection<CallPeerInfo> Peers { get; } = [];

    /// <summary>Журнал звонков: направление, вид, длительность, статус (CA-09).</summary>
    public ObservableCollection<CallHistoryEntry> History { get; } = [];

    /// <summary>Выбранный собеседник.</summary>
    [ObservableProperty]
    private CallPeerInfo? _selectedPeer;

    /// <summary>Адрес пира для добавления в каталог: /ip4/…/tcp/…/p2p/… (§8.1).</summary>
    [ObservableProperty]
    private string _peerAddress = string.Empty;

    /// <summary>Имя добавляемого пира.</summary>
    [ObservableProperty]
    private string _peerName = string.Empty;

    /// <summary>Текущее состояние звонка.</summary>
    [ObservableProperty]
    private CallUiStatus _status = CallUiStatus.Idle;

    /// <summary>Входящий вызов: имя и роль звонящего (§9.2, экран 11).</summary>
    [ObservableProperty]
    private CallIncomingRequest? _incomingCall;

    /// <summary>Кадр видео собеседника.</summary>
    [ObservableProperty]
    private Bitmap? _remoteVideo;

    /// <summary>Видео собеседника ещё не пришло: показывается подсказка в панели.</summary>
    public bool NoRemoteVideo => RemoteVideo is null;

    /// <summary>Смена кадра собеседника: обновляется и подсказка в панели.</summary>
    partial void OnRemoteVideoChanged(Bitmap? value) => OnPropertyChanged(nameof(NoRemoteVideo));

    /// <summary>Локальное превью.</summary>
    [ObservableProperty]
    private Bitmap? _localPreview;

    /// <summary>Сообщение об ошибке.</summary>
    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>
    /// Звонок не идёт: показывается выбор собеседника. После завершения звонка
    /// панель выбора остаётся на месте — итог звонка виден рядом с ней (AC-14).
    /// </summary>
    public bool IsIdle => Status.State is CallState.Idle
        or CallState.Ended or CallState.Rejected or CallState.Busy or CallState.Missed or CallState.Failed;

    /// <summary>Идёт исходящий вызов: собеседник ещё не ответил.</summary>
    public bool IsRinging => Status.State == CallState.OutgoingRinging;

    /// <summary>Входящий вызов ждёт ответа (CA-01).</summary>
    public bool HasIncomingCall => Status.State == CallState.IncomingRinging;

    /// <summary>Звонок соединён: показывается экран 12.</summary>
    public bool IsInCall => Status.State is CallState.Connecting or CallState.Active;

    /// <summary>Звонок завершён или отклонён: показывается результат.</summary>
    public bool IsFinished => Status.State is CallState.Ended or CallState.Rejected or CallState.Busy or CallState.Missed or CallState.Failed;

    /// <summary>Текст состояния звонка для интерфейса (§9.4).</summary>
    public string StateText => Status.State switch
    {
        CallState.Idle => "Звонков нет",
        CallState.OutgoingRinging => "Вызов…",
        CallState.IncomingRinging => "Входящий вызов",
        CallState.Connecting => "Соединение…",
        CallState.Active => "Звонок идёт",
        CallState.Ended => "Звонок завершён",
        CallState.Rejected => "Вызов отклонён",
        CallState.Busy => "Собеседник занят",
        CallState.Missed => "Пропущенный звонок",
        CallState.Failed => "Звонок не состоялся",
        _ => Status.State.ToString(),
    };

    /// <summary>Таймер звонка: минуты и секунды (CA-07).</summary>
    public string DurationText
    {
        get
        {
            var total = Status.DurationSeconds;
            return $"{total / 60:00}:{total % 60:00}";
        }
    }

    /// <summary>Микрофон включён.</summary>
    public bool MicrophoneOn => Status.MicrophoneEnabled;

    /// <summary>Камера включена.</summary>
    public bool CameraOn => Status.CameraEnabled;

    /// <summary>Динамик включён.</summary>
    public bool SpeakerOn => Status.SpeakerEnabled;

    /// <summary>Подпись кнопки микрофона: состояние дублируется текстом (§9.5).</summary>
    public string MicrophoneLabel => MicrophoneOn ? "Микрофон: вкл." : "Микрофон: выкл.";

    /// <summary>Подпись кнопки камеры.</summary>
    public string CameraLabel => CameraOn ? "Камера: вкл." : "Камера: выкл.";

    /// <summary>Подпись кнопки динамика.</summary>
    public string SpeakerLabel => SpeakerOn ? "Динамик: вкл." : "Динамик: выкл.";

    /// <summary>Модуль захвата камеры: его наличие объясняется в интерфейсе.</summary>
    public ICameraCapture? Camera { get; }

    /// <summary>Модуль захвата микрофона: его наличие объясняется в интерфейсе.</summary>
    public IMicrophoneCapture? Microphone { get; }

    /// <summary>
    /// Камера доступна на устройстве. Пока устройство ищется в фоне, камера не
    /// отвергается: отказ известен только после перечисления.
    /// </summary>
    public bool CameraAvailable => Camera is null || Camera.IsAvailable || !Camera.IsReady;

    /// <summary>Микрофон доступен на устройстве.</summary>
    public bool MicrophoneAvailable => Microphone is null || Microphone.IsAvailable;

    /// <summary>Примечание о камере: без камеры предлагается звуковой режим (CA-08).</summary>
    public string CameraNote
    {
        get
        {
            if (Camera is null)
            {
                return "Камера недоступна: предлагается звонок только со звуком.";
            }

            if (!Camera.IsReady)
            {
                // Устройство ищется в фоне: сообщаем об ожидании, а не об отказе.
                return "Камера: устройство ищется…";
            }

            if (!Camera.IsAvailable)
            {
                return "Камера недоступна: предлагается звонок только со звуком.";
            }

            var name = Camera.DeviceName;

            return string.IsNullOrWhiteSpace(name)
                ? "Камера: тестовый узор."
                : $"Камера: {name}.";
        }
    }

    /// <summary>Примечание о микрофоне.</summary>
    public string MicrophoneNote
    {
        get
        {
            if (Microphone is null || !Microphone.IsAvailable)
            {
                return "Микрофон недоступен: передаётся тестовый сигнал.";
            }

            var name = Microphone.DeviceName;

            return string.IsNullOrWhiteSpace(name)
                ? "Микрофон: устройство захвата готово."
                : $"Микрофон: {name}.";
        }
    }

    /// <summary>Адрес пира для автоматического вызова: демонстрация звонка.</summary>
    public string? AutoPeerAddress { get; set; }

    /// <summary>Принимать входящий вызов без действия пользователя: режим демонстрации.</summary>
    public bool AutoAccept { get; set; }

    /// <summary>Есть сообщение об ошибке: строка показывается в интерфейсе.</summary>
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    /// <summary>Выбирает собеседника из каталога.</summary>
    [RelayCommand]
    private void SelectPeer(CallPeerInfo peer) => SelectedPeer = peer;

    /// <summary>Обновляет список собеседников и журнал звонков.</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        Peers.Clear();

        foreach (var peer in await _peers.ListPeersAsync().ConfigureAwait(true))
        {
            Peers.Add(peer);
        }

        History.Clear();

        foreach (var entry in await _history.ListAsync().ConfigureAwait(true))
        {
            History.Add(entry);
        }
    }

    /// <summary>Добавляет пира в каталог по адресу из инвайта (§8.1).</summary>
    [RelayCommand]
    private async Task AddPeerAsync()
    {
        ErrorMessage = null;

        var address = PeerAddress.Trim();
        var peerId = CallTopic.PeerIdOf(address);

        if (peerId.Length == 0)
        {
            ErrorMessage = "Адрес должен содержать идентификатор пира: /ip4/…/tcp/…/p2p/…";
            return;
        }

        var name = PeerName.Trim();
        if (name.Length == 0)
        {
            name = peerId.Length <= 8 ? peerId : peerId[..8];
        }

        await _peers.SavePeerAsync(
            new CallPeerInfo(peerId, name, string.Empty, address, DateTimeOffset.UtcNow)).ConfigureAwait(true);

        PeerAddress = string.Empty;
        PeerName = string.Empty;
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Видеозвонок выбранному собеседнику (CA-01).</summary>
    [RelayCommand]
    private async Task StartVideoCallAsync() => await StartCallAsync(true).ConfigureAwait(true);

    /// <summary>Аудиозвонок выбранному собеседнику (CA-01).</summary>
    [RelayCommand]
    private async Task StartAudioCallAsync() => await StartCallAsync(false).ConfigureAwait(true);

    /// <summary>Принимает входящий вызов с видео (CA-01).</summary>
    [RelayCommand]
    private async Task AcceptVideoCallAsync() => await AcceptCallAsync(true).ConfigureAwait(true);

    /// <summary>Принимает входящий вызов только со звуком (CA-01).</summary>
    [RelayCommand]
    private async Task AcceptAudioCallAsync() => await AcceptCallAsync(false).ConfigureAwait(true);

    /// <summary>Отклоняет входящий вызов (CA-01).</summary>
    [RelayCommand]
    private async Task RejectCallAsync()
    {
        var call = IncomingCall;
        if (call is null)
        {
            return;
        }

        await _calls.RejectCallAsync(call.CallId).ConfigureAwait(true);
        IncomingCall = null;
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Завершает звонок (CA-07).</summary>
    [RelayCommand]
    private async Task EndCallAsync()
    {
        var callId = Status.CallId;
        if (callId.Length == 0)
        {
            return;
        }

        await _calls.EndCallAsync(callId).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Переключает микрофон (CA-07).</summary>
    [RelayCommand]
    private void ToggleMicrophone() => _calls.SetMicrophoneEnabled(!MicrophoneOn);

    /// <summary>Переключает камеру (CA-07).</summary>
    [RelayCommand]
    private void ToggleCamera() => _calls.SetCameraEnabled(!CameraOn);

    /// <summary>Переключает динамик (CA-07).</summary>
    [RelayCommand]
    private void ToggleSpeaker() => _calls.SetSpeakerEnabled(!SpeakerOn);

    /// <summary>Поворачивает локальное видео (CA-07).</summary>
    [RelayCommand]
    private void RotateCamera() => _calls.RotateCamera();

    private async Task StartCallAsync(bool video)
    {
        ErrorMessage = null;

        var peer = SelectedPeer;
        if (peer is null)
        {
            ErrorMessage = "Выберите собеседника или добавьте пира по адресу.";
            return;
        }

        if (!await _calls.StartCallAsync(peer, video).ConfigureAwait(true))
        {
            ErrorMessage = "Звонок не начался: нет связи с пиром.";
        }
    }

    private async Task AcceptCallAsync(bool video)
    {
        var call = IncomingCall;
        if (call is null)
        {
            return;
        }

        ErrorMessage = null;

        if (!await _calls.AcceptCallAsync(call.CallId, video).ConfigureAwait(true))
        {
            ErrorMessage = "Вызов не принят: сигнал не дошёл.";
            return;
        }

        IncomingCall = null;
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Состояние звонка приходит из потока движка: обновление интерфейса —
    /// только в потоке UI (§9.1: сеть не блокирует интерфейс).
    /// </summary>
    private void OnCallStatusChanged(CallUiStatus value)
    {
        Dispatcher.UIThread.Post(() =>
        {
            Status = value;

            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(IsRinging));
            OnPropertyChanged(nameof(HasIncomingCall));
            OnPropertyChanged(nameof(IsInCall));
            OnPropertyChanged(nameof(IsFinished));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(MicrophoneOn));
            OnPropertyChanged(nameof(CameraOn));
            OnPropertyChanged(nameof(SpeakerOn));
            OnPropertyChanged(nameof(MicrophoneLabel));
            OnPropertyChanged(nameof(CameraLabel));
            OnPropertyChanged(nameof(SpeakerLabel));
        });
    }

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    private void OnIncomingCall(CallIncomingRequest request)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IncomingCall = request;
            OnPropertyChanged(nameof(HasIncomingCall));

            // Системное уведомление: звонок может прийти, пока окно свёрнуто (ST-02, CA-06).
            _notifier?.Show(new SystemNotification(
                "Входящий звонок",
                request.PeerName + " звонит",
                SystemNotificationKind.IncomingCall));

            // Режим демонстрации: входящий вызов принимается сразу.
            if (AutoAccept)
            {
                _ = AcceptCallAsync(true);
            }
        });
    }

    /// <summary>
    /// Автоматический вызов указанному пиру: демонстрация экрана звонка (CA-01).
    /// </summary>
    public async Task StartAutoCallAsync()
    {
        var address = AutoPeerAddress?.Trim() ?? string.Empty;
        var peerId = CallTopic.PeerIdOf(address);

        if (peerId.Length == 0)
        {
            return;
        }

        var peer = new CallPeerInfo(
            peerId,
            peerId.Length <= 8 ? peerId : peerId[..8],
            string.Empty,
            address,
            DateTimeOffset.UtcNow);

        await _peers.SavePeerAsync(peer).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);

        SelectedPeer = Peers.FirstOrDefault(x => x.PeerId == peerId);
        await StartCallAsync(true).ConfigureAwait(true);
    }

    private void OnRemoteVideo(CallVideoFrame frame)
    {
        // Кадры приходят из потока движка: отрисовка — только в потоке интерфейса.
        Dispatcher.UIThread.Post(() =>
        {
            // Троттлеры потоков раздельные: локальное превью не должно отнимать
            // окно отрисовки у видео собеседника — иначе удалённый кадр вытесняется.
            if (!ShouldRenderRemote())
            {
                return;
            }

            RemoteVideo = ToBitmap(frame);
        });
    }

    private void OnLocalVideo(CallVideoFrame frame)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ShouldRenderLocal())
            {
                return;
            }

            LocalPreview = ToBitmap(frame);
        });
    }

    /// <summary>Ограничивает частоту отрисовки видео собеседника.</summary>
    private bool ShouldRenderRemote()
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;

        if (now - _lastRemoteRenderTicks < RemoteRenderIntervalTicks)
        {
            return false;
        }

        _lastRemoteRenderTicks = now;
        return true;
    }

    /// <summary>Ограничивает частоту отрисовки локального превью.</summary>
    private bool ShouldRenderLocal()
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;

        if (now - _lastLocalRenderTicks < LocalRenderIntervalTicks)
        {
            return false;
        }

        _lastLocalRenderTicks = now;
        return true;
    }

    /// <summary>Кадр BGRA превращается в изображение интерфейса.</summary>
    private static Bitmap? ToBitmap(CallVideoFrame frame)
    {
        if (frame.Pixels.Length == 0 || frame.Width <= 0 || frame.Height <= 0)
        {
            return null;
        }

        // Буфер должен ровно соответствовать кадру: иначе размер несовпадёт с данными.
        if (frame.Pixels.Length < frame.Width * frame.Height * 4)
        {
            return null;
        }

        var handle = GCHandle.Alloc(frame.Pixels, GCHandleType.Pinned);

        try
        {
            return new WriteableBitmap(
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque,
                handle.AddrOfPinnedObject(),
                new PixelSize(frame.Width, frame.Height),
                new Vector(96, 96),
                frame.Width * 4);
        }
        finally
        {
            handle.Free();
        }
    }


    /// <summary>Адреса STUN и TURN: по одному в строке (ST-01, CA-05).</summary>
    [ObservableProperty]
    private string _iceServersText = string.Empty;

    /// <summary>Всегда через TURN: прямой адрес скрыт от собеседника (CA-10).</summary>
    [ObservableProperty]
    private bool _alwaysUseTurn;

    /// <summary>Принимать звонки в фоне: приложение остаётся живым (ST-01, CA-06).</summary>
    [ObservableProperty]
    private bool _acceptCallsInBackground;

    /// <summary>Состояние настроек звонков: одной строкой о том, что сохранено (ST-03).</summary>
    [ObservableProperty]
    private string _callSettingsStatus = "Настройки звонков: загружаются…";

    /// <summary>Ошибка настроек звонков: неверный адрес называется прямо.</summary>
    [ObservableProperty]
    private string _callSettingsError = string.Empty;

    /// <summary>TURN настроен: без него соединение через NAT невозможно (CA-05).</summary>
    public bool HasTurn => _settings?.Current.HasTurn ?? false;

    /// <summary>Правило соединения: по умолчанию прямое, релей — по выбору (CA-10).</summary>
    public string ConnectionPolicyText
    {
        get
        {
            if (!AlwaysUseTurn)
            {
                return "Прямое соединение предпочтительнее, TURN — запасной путь через NAT (CA-05).";
            }

            return HasTurn
                ? "Соединение только через TURN: прямой адрес скрыт от собеседника (CA-10)."
                : "Режим «всегда через TURN» включён, но адрес TURN не задан: пока действует прямое соединение.";
        }
    }

    /// <summary>Поддерживается ли приём звонков в фоне на этой платформе (CA-06).</summary>
    public bool CanAcceptCallsInBackground => _background?.IsSupported ?? false;

    /// <summary>
    /// Читает настройки звонков при старте: адреса STUN/TURN и режим релея.
    /// После этого следующий звонок идёт с указанными пользователем адресами (ST-01, CA-05).
    /// </summary>
    public async Task InitializeCallSettingsAsync()
    {
        if (_settings is not null)
        {
            var settings = await _settings.InitializeAsync().ConfigureAwait(true);

            _applyingSettings = true;
            try
            {
                IceServersText = string.Join('\n', settings.IceServers);
                AlwaysUseTurn = settings.AlwaysUseTurn;
            }
            finally
            {
                _applyingSettings = false;
            }
        }

        if (_background is not null)
        {
            _applyingSettings = true;
            try
            {
                AcceptCallsInBackground = _background.IsEnabled;
            }
            finally
            {
                _applyingSettings = false;
            }
        }

        OnPropertyChanged(nameof(HasTurn));
        OnPropertyChanged(nameof(ConnectionPolicyText));
        CallSettingsStatus = DescribeCallSettings();
    }

    /// <summary>Сохраняет адреса STUN и TURN: применяются к следующему звонку (ST-01, CA-05).</summary>
    [RelayCommand]
    private async Task SaveCallSettingsAsync()
    {
        if (_settings is null)
        {
            CallSettingsError = "Настройки звонков в этой сборке недоступны.";
            return;
        }

        var result = await _settings.SaveAsync(IceServersText, AlwaysUseTurn).ConfigureAwait(true);

        _applyingSettings = true;
        try
        {
            IceServersText = string.Join('\n', result.Settings.IceServers);
            AlwaysUseTurn = result.Settings.AlwaysUseTurn;
        }
        finally
        {
            _applyingSettings = false;
        }

        OnPropertyChanged(nameof(HasTurn));
        OnPropertyChanged(nameof(ConnectionPolicyText));

        CallSettingsError = result.Rejected.Count > 0
            ? "Отброшены неверные адреса: " + string.Join(", ", result.Rejected)
            : string.Empty;

        CallSettingsStatus = result.Rejected.Count > 0
            ? "Сохранено с замечанием: часть адресов отброшена."
            : "Настройки сохранены: применяются к следующему звонку.";
    }

    /// <summary>Режим «всегда через TURN» включается сразу и сохраняется (CA-10).</summary>
    partial void OnAlwaysUseTurnChanged(bool value)
    {
        if (_applyingSettings)
        {
            return;
        }

        _ = ApplyAlwaysUseTurnAsync(value);
    }

    /// <summary>Приём звонков в фоне: тот же фоновый режим, что на экране «Фон» (CA-06).</summary>
    partial void OnAcceptCallsInBackgroundChanged(bool value)
    {
        if (_applyingSettings)
        {
            return;
        }

        _ = ApplyAcceptCallsInBackgroundAsync(value);
    }

    private async Task ApplyAlwaysUseTurnAsync(bool value)
    {
        if (_settings is null)
        {
            return;
        }

        var result = await _settings.SaveAsync(IceServersText, value).ConfigureAwait(true);

        OnPropertyChanged(nameof(HasTurn));
        OnPropertyChanged(nameof(ConnectionPolicyText));

        CallSettingsError = result.Rejected.Count > 0
            ? "Отброшены неверные адреса: " + string.Join(", ", result.Rejected)
            : string.Empty;

        CallSettingsStatus = value
            ? "Сохранено: соединение только через TURN (CA-10)."
            : "Сохранено: прямое соединение предпочтительнее (CA-05).";
    }

    private async Task ApplyAcceptCallsInBackgroundAsync(bool value)
    {
        if (_background is null)
        {
            return;
        }

        await _background.SetEnabledAsync(value).ConfigureAwait(true);

        CallSettingsStatus = value
            ? "Фоновый режим включён: приложение принимает звонки в фоне (CA-06)."
            : "Фоновый режим выключен: закрытие окна завершает приложение (CA-06).";
    }

    /// <summary>Одной строкой о том, как пойдёт звонок сейчас (ST-03).</summary>
    private string DescribeCallSettings()
    {
        var turn = HasTurn
            ? "TURN задан"
            : "TURN не задан: при мобильной сети звонок может не состояться";

        var policy = AlwaysUseTurn && HasTurn
            ? "только релей"
            : AlwaysUseTurn
                ? "релей запрошен, но без адреса TURN"
                : "прямое соединение предпочтительнее";

        return turn + "; " + policy + ".";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _calls.StatusChanged -= OnCallStatusChanged;
        _calls.RemoteVideoReceived -= OnRemoteVideo;
        _calls.LocalVideoCaptured -= OnLocalVideo;
        _calls.IncomingCall -= OnIncomingCall;
    }
}
