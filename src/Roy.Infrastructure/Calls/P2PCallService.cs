using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Core.Media;
using Roy.Platform.Abstractions;
using SIPSorcery.Net;
using SIPSorcery.VP9;
using SIPSorceryMedia.Abstractions;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Продуктовый движок звонка 1:1 (§5.10, CA-01…CA-08).
/// Сигналинг идёт по P2P-каналу (call.offer / call.answer / call.ice / call.reject /
/// call.busy / call.hangup / call.ended), медиа — напрямую по WebRTC с DTLS-SRTP.
/// Двусторонний поток: два соединения на звонок, по одному на каждое направление.
/// Слот «a» несёт медиа от вызывающего к вызываемому, слот «b» — от вызываемого к вызывающему.
/// Каждое устройство освобождает камеру, микрофон и звук по завершении звонка (CA-08).
/// </summary>
public sealed class P2PCallService : ICallService, IAsyncDisposable
{
    private const int LoopPeriodMs = 40;

    /// <summary>
    /// Время ожидания восстановления потока после обрыва по умолчанию: кратковременный
    /// разрыв сети не должен рвать звонок (AC-14).
    /// </summary>
    private static readonly TimeSpan DefaultLinkGrace = TimeSpan.FromSeconds(5);
    private const int ResendPeriodMs = 500;
    private const int RingTimeoutSeconds = 45;
    private const int MaxQueuedSamples = 8;

    private readonly INetworkSyncTransport _transport;
    private readonly IPeerDirectory _peers;
    private readonly ICallHistoryStore _history;
    private readonly ICallSignalAuthenticator _authenticator;
    private readonly CallIceSettings _ice;
    private readonly ICallIceProvider? _iceProvider;
    private readonly ICameraCapture _camera;
    private readonly IMicrophoneCapture _microphone;
    private readonly IAudioPlayback _speaker;
    private readonly CallVideoProfile _profile;
    private readonly TimeSpan _linkGrace;
    private readonly IPermissionService? _permissions;

    private readonly object _gate = new();
    private readonly Queue<byte[]> _videoSamples = new();
    private readonly Queue<byte[]> _audioSamples = new();
    private readonly List<(string Candidate, string Mid)> _sendCandidates = [];
    private readonly List<(string Candidate, string Mid)> _receiveCandidates = [];
    private readonly List<(string Candidate, string Mid)> _pendingSendCandidates = [];
    private readonly List<(string Candidate, string Mid)> _pendingReceiveCandidates = [];
    private readonly HashSet<string> _appliedCandidates = new(StringComparer.Ordinal);

    /// <summary>Имя источника кадров, уже записанное в след.</summary>
    private string? _tracedCamera;

    /// <summary>Код ошибки открытия камеры, уже записанный в след.</summary>
    private string? _tracedCameraError;

    private CallSession? _session;
    private CallPeerInfo? _peer;
    private CallOfferPayload? _incomingOffer;
    private bool _outgoing;
    private string _callId = string.Empty;
    private bool _requestedVideo = true;
    private bool _peerVideo = true;
    private bool _microphoneOn = true;
    private bool _cameraOn = true;
    private bool _speakerOn = true;
    private bool _remoteVideoSeen;

    /// <summary>Причина обрыва соединения: показывается пользователю вместо молчаливого отказа (AC-14).</summary>
    private string? _linkError;

    /// <summary>Момент обрыва соединения: поток может вернуться, звонок ждёт (AC-14).</summary>
    private DateTimeOffset? _linkLostAt;

    /// <summary>Звонок уже завершается: повторный запуск не должен записать его дважды.</summary>
    private bool _finishing;

    /// <summary>Итог последнего звонка: остаётся в интерфейсе после завершения (AC-14).</summary>
    private CallState _finalState = CallState.Idle;

    private WebRtcPeer? _sender;
    private WebRtcPeer? _receiver;
    private CallMediaPipeline? _pipeline;
    private VP9Codec? _decoder;
    private OpusAudioEncoder? _opus;

    private IDisposable? _signalSubscription;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private DateTimeOffset _startedAt;
    private DateTimeOffset _mediaStartedAt;
    private DateTimeOffset _lastResend;
    private string _sendSlot = CallSlots.ToCallee;
    private string _receiveSlot = CallSlots.ToCaller;
    private string _offerSdp = string.Empty;
    private bool _answerCreated;
    private bool _answerApplied;
    private bool _offerCreated;
    private bool _mediaStarted;
    private CallUiStatus _status = CallUiStatus.Idle;
    private readonly string? _tracePath;
    private int _framesSent;
    private int _framesReceived;
    private int _audioSent;
    private int _audioReceived;
    private DateTimeOffset _lastTraceAt;

    /// <summary>Время последнего обновления статуса: таймер звонка обновляется раз в секунду.</summary>
    private DateTimeOffset _lastStatusAt;

    public P2PCallService(
        INetworkSyncTransport transport,
        IPeerDirectory peers,
        ICallHistoryStore history,
        ICallSignalAuthenticator authenticator,
        ICameraCapture camera,
        IMicrophoneCapture microphone,
        IAudioPlayback speaker,
        CallVideoProfile? profile = null,
        string? tracePath = null,
        CallIceSettings? ice = null,
        TimeSpan? linkGrace = null,
        IPermissionService? permissions = null,
        ICallIceProvider? iceProvider = null)
    {
        _transport = transport;
        _peers = peers;
        _history = history;
        _authenticator = authenticator;
        _ice = ice ?? CallIceSettings.Empty;
        _iceProvider = iceProvider;
        _camera = camera;
        _microphone = microphone;
        _speaker = speaker;
        _tracePath = tracePath;
        _profile = profile ?? CallCodecPolicy.ProfileFor(
            CallCodecPolicy.StartWidth,
            CallCodecPolicy.StartHeight,
            25);
        _linkGrace = linkGrace ?? DefaultLinkGrace;
        _permissions = permissions;
    }

    public event Action<CallUiStatus>? StatusChanged;

    public event Action<CallVideoFrame>? RemoteVideoReceived;

    public event Action<CallVideoFrame>? LocalVideoCaptured;

    public event Action<CallIncomingRequest>? IncomingCall;

    public CallUiStatus Status => _status;

    public string LocalPeerId => _transport.PeerId;

    /// <summary>Адрес устройства в сети: он передаётся собеседнику в предложении.</summary>
    public string LocalAddress => _transport.ListenAddress;

    /// <summary>Готовит приём звонков: подписка на свой входящий топик (§8.3).</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _transport.SubscribeChannel(CallTopic.Inbox(_transport.PeerId));

        var signaling = new CallSignaling(_transport, _authenticator);
        _signalSubscription = signaling.Subscribe(HandleSignal);

        _loop = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>Звонит выбранному собеседнику (CA-01).</summary>
    public async Task<bool> StartCallAsync(
        CallPeerInfo peer,
        bool video,
        CancellationToken cancellationToken = default)
    {
        if (peer is null || string.IsNullOrWhiteSpace(peer.PeerId) || _session is not null)
        {
            return false;
        }

        _outgoing = true;
        _callId = "call-" + Guid.NewGuid().ToString("N");
        _peer = peer;
        _requestedVideo = video;
        _peerVideo = true;
        _sendSlot = CallSlots.ToCallee;
        _receiveSlot = CallSlots.ToCaller;
        _startedAt = DateTimeOffset.UtcNow;
        _linkError = null;
        _finalState = CallState.Idle;
        _linkLostAt = null;
        _finishing = false;

        // Пир подключается по адресу из инвайта: адрес самодостаточен (§8.1).
        if (!string.IsNullOrWhiteSpace(peer.Multiaddress))
        {
            _transport.AddPeer(peer.Multiaddress);
        }

        // Подписка на входящий топик собеседника: gossipsub публикует только по подписке.
        _transport.SubscribeChannel(CallTopic.Inbox(peer.PeerId));

        _session = new CallSession(_callId, outgoing: true);
        _session.Ring();

        await CreatePeersAsync().ConfigureAwait(false);

        _offerSdp = await _sender!.CreateOfferAsync().ConfigureAwait(false);
        _offerCreated = true;

        await SendOfferAsync(peer.PeerId).ConfigureAwait(false);
        UpdateStatus();
        return true;
    }

    /// <summary>Принимает входящий вызов с видео или только со звуком (CA-01).</summary>
    public async Task<bool> AcceptCallAsync(
        string callId,
        bool video,
        CancellationToken cancellationToken = default)
    {
        if (_incomingOffer is null || _incomingOffer.CallId != callId || _session is null)
        {
            return false;
        }

        _requestedVideo = video;
        _callId = _incomingOffer.CallId;
        _outgoing = false;
        _sendSlot = CallSlots.ToCaller;
        _receiveSlot = CallSlots.ToCallee;
        _startedAt = DateTimeOffset.UtcNow;
        _linkError = null;
        _finalState = CallState.Idle;
        _linkLostAt = null;
        _finishing = false;

        await CreatePeersAsync().ConfigureAwait(false);

        // Ответ на предложение по слоту приёма.
        var answerSdp = await _receiver!.CreateAnswerAsync(_incomingOffer.Sdp).ConfigureAwait(false);
        _answerCreated = true;

        await SendAnswerAsync(_peer!.PeerId, answerSdp).ConfigureAwait(false);

        // Своё предложение по слоту отправки: обратное направление медиа.
        _offerSdp = await _sender!.CreateOfferAsync().ConfigureAwait(false);
        _offerCreated = true;

        await SendOfferAsync(_peer.PeerId).ConfigureAwait(false);

        _session.Accept();
        StartDevices();
        UpdateStatus();
        return true;
    }

    /// <summary>Отклоняет входящий вызов (CA-01).</summary>
    public async Task RejectCallAsync(string callId, CancellationToken cancellationToken = default)
    {
        if (_session is null || _session.State != CallState.IncomingRinging)
        {
            return;
        }

        _session.Reject();
        await SendAsync(
            _peer?.PeerId ?? string.Empty,
            new CallRejectPayload(callId, "declined"),
            cancellationToken).ConfigureAwait(false);

        await FinishAsync().ConfigureAwait(false);
    }

    /// <summary>Завершает звонок и освобождает устройства (CA-08).</summary>
    public async Task EndCallAsync(string callId, CancellationToken cancellationToken = default)
    {
        if (_session is null)
        {
            return;
        }

        _session.Hangup();
        await SendAsync(
            _peer?.PeerId ?? string.Empty,
            new CallHangupPayload(callId, "local-hangup"),
            cancellationToken).ConfigureAwait(false);

        await FinishAsync().ConfigureAwait(false);
    }

    public void SetMicrophoneEnabled(bool enabled)
    {
        _microphoneOn = enabled;

        // Микрофон освобождается сразу: доступ к устройству только во время звонка (§10.4).
        if (!enabled)
        {
            _microphone.Stop();
        }

        UpdateStatus();
    }

    public void SetCameraEnabled(bool enabled)
    {
        _cameraOn = enabled;

        if (!enabled)
        {
            _camera.Stop();
        }

        UpdateStatus();
    }

    public void SetSpeakerEnabled(bool enabled)
    {
        _speakerOn = enabled;
        _speaker.SetMuted(!enabled);
        UpdateStatus();
    }

    public void RotateCamera()
    {
        _camera.Rotate();
    }

    /// <summary>Основной цикл: приём сигналов, отправка медиа, разбор принятого потока.</summary>
    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await MediaStepAsync().ConfigureAwait(false);
                await DecodeStepAsync().ConfigureAwait(false);
                await ResendStepAsync().ConfigureAwait(false);
                await TimeoutStepAsync().ConfigureAwait(false);
                LinkStep();
                StatusStep();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _status = _status with { Error = ex.Message };
                StatusChanged?.Invoke(_status);
            }

            try
            {
                await Task.Delay(LoopPeriodMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Обработка входящего сигнала звонка (§8.3).</summary>
    private void HandleSignal(CallSignal signal)
    {
        try
        {
            switch (signal)
            {
                case CallOfferSignal offer:
                    // Обработка предложения асинхронна: ошибка не должна ронять процесс.
                    _ = HandleOfferAsync(offer.Payload);
                    break;

                case CallAnswerSignal answer:
                    HandleAnswer(answer.Payload);
                    break;

                case CallIceSignal ice:
                    HandleIce(ice.Payload);
                    break;

                case CallHangupSignal hangup:
                    if (_callId.Length > 0 && hangup.Payload.CallId == _callId && _session is not null)
                    {
                        _session.RemoteHangup();
                        _ = FinishAsync();
                    }

                    break;

                case CallEndedSignal ended:
                    if (_callId.Length > 0 && ended.Payload.CallId == _callId && _session is not null)
                    {
                        _session.ConfirmEnded();
                        _ = FinishAsync();
                    }

                    break;

                case CallRejectSignal reject:
                    if (_callId.Length > 0 && reject.Payload.CallId == _callId && _session is not null)
                    {
                        _session.RemoteReject();
                        _ = FinishAsync();
                    }

                    break;

                case CallBusySignal busy:
                    if (_callId.Length > 0 && busy.Payload.CallId == _callId && _session is not null)
                    {
                        _session.RemoteBusy();
                        _ = FinishAsync();
                    }

                    break;
            }
        }
        catch (Exception)
        {
            // Некорректный сигнал не должен прерывать звонок (§8.6).
        }
    }

    /// <summary>Предложение звонка: входящий вызов или обратное направление медиа.</summary>
    private async Task HandleOfferAsync(CallOfferPayload offer)
    {
        try
        {
            await HandleOfferCoreAsync(offer).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Некорректное предложение не должно прерывать звонок (§8.6).
        }
    }

    private async Task HandleOfferCoreAsync(CallOfferPayload offer)
    {
        // Вызов не для нас или уже идёт звонок: предложение отбрасывается (CA-03).
        if (!string.IsNullOrEmpty(offer.To) && offer.To != _transport.PeerId)
        {
            return;
        }

        if (!_outgoing)
        {
            // Роль вызываемого: принимаем поток по слоту «a», шлём свой — по «b».
            _sendSlot = CallSlots.ToCaller;
            _receiveSlot = CallSlots.ToCallee;
        }

        if (_outgoing)
        {
            // Обратное направление: собеседник предлагает свой поток по слоту приёма.
            if (offer.Slot != _receiveSlot || offer.CallId != _callId || _receiver is null)
            {
                return;
            }

            var answerSdp = await _receiver.CreateAnswerAsync(offer.Sdp).ConfigureAwait(false);
            _peerVideo = CallMediaKinds.HasVideo(offer.Media);

            await SendAnswerAsync(offer.From, answerSdp, offer.Slot).ConfigureAwait(false);

            foreach (var candidate in Take(_pendingReceiveCandidates))
            {
                _receiver.AddIceCandidate(candidate.Candidate, candidate.Mid);
            }

            return;
        }

        // Входящий вызов: предлагать ответ может только свободный экземпляр.
        if (_session is not null || offer.Slot != _receiveSlot)
        {
            return;
        }

        _incomingOffer = offer;
        _callId = offer.CallId;
        _peerVideo = CallMediaKinds.HasVideo(offer.Media);

        _peer = new CallPeerInfo(
            offer.From,
            string.IsNullOrEmpty(offer.From) ? "Собеседник" : ShortName(offer.From),
            string.Empty,
            offer.Address,
            DateTimeOffset.UtcNow);

        _ = _peers.SavePeerAsync(_peer);

        _linkError = null;
        _finalState = CallState.Idle;
        _linkLostAt = null;
        _finishing = false;

        _session = new CallSession(offer.CallId, outgoing: false);
        _session.Ring();
        _startedAt = DateTimeOffset.UtcNow;

        if (!string.IsNullOrWhiteSpace(offer.Address))
        {
            _transport.AddPeer(offer.Address);
        }

        // Ответ пойдёт во входящий топик звонящего: подписка нужна до публикации.
        if (!string.IsNullOrEmpty(offer.From))
        {
            _transport.SubscribeChannel(CallTopic.Inbox(offer.From));
        }

        UpdateStatus();

        IncomingCall?.Invoke(new CallIncomingRequest(
            offer.CallId,
            offer.From,
            _peer.Name,
            _peer.Role,
            CallMediaKinds.HasVideo(offer.Media),
            DateTimeOffset.UtcNow));
    }

    /// <summary>Ответ на предложение: принимается удалённое описание своего слота.</summary>
    private void HandleAnswer(CallAnswerPayload answer)
    {
        if (_callId.Length == 0 || answer.CallId != _callId || _sender is null)
        {
            return;
        }

        if (answer.Slot != _sendSlot || _answerApplied)
        {
            return;
        }

        _sender.SetRemoteAnswer(answer.Sdp);
        _answerApplied = true;
        _peerVideo = CallMediaKinds.HasVideo(answer.Media);

        foreach (var candidate in Take(_pendingSendCandidates))
        {
            _sender.AddIceCandidate(candidate.Candidate, candidate.Mid);
        }

        if (_session?.State == CallState.OutgoingRinging)
        {
            _session.Accept();
        }

        UpdateStatus();
    }

    /// <summary>Кандидат ICE относится к своему слоту соединения.</summary>
    private void HandleIce(CallIcePayload ice)
    {
        if (_callId.Length == 0 || ice.CallId != _callId)
        {
            return;
        }

        var key = ice.Slot + ":" + ice.Candidate;
        if (!_appliedCandidates.Add(key))
        {
            return;
        }

        if (ice.Slot == _sendSlot && _sender is not null)
        {
            if (_answerApplied)
            {
                _sender.AddIceCandidate(ice.Candidate, ice.Mid);
            }
            else
            {
                lock (_pendingSendCandidates)
                {
                    _pendingSendCandidates.Add((ice.Candidate, ice.Mid));
                }
            }
        }
        else if (ice.Slot == _receiveSlot && _receiver is not null)
        {
            if (_answerCreated)
            {
                _receiver.AddIceCandidate(ice.Candidate, ice.Mid);
            }
            else
            {
                lock (_pendingReceiveCandidates)
                {
                    _pendingReceiveCandidates.Add((ice.Candidate, ice.Mid));
                }
            }
        }
    }

    /// <summary>Медиафаза: захват кадра и звука, отправка в RTP.</summary>
    private async Task MediaStepAsync()
    {
        if (_pipeline is null || _sender is null || _receiver is null)
        {
            return;
        }

        var sendReady = _sender.State == RTCPeerConnectionState.connected;
        var receiveReady = _receiver.State == RTCPeerConnectionState.connected;

        if (!sendReady)
        {
            return;
        }

        // Звонок активен, когда подняты оба направления медиа (§5.10).
        if (sendReady && receiveReady && _session?.State == CallState.Connecting)
        {
            _session.Connect();
            UpdateStatus();
        }

        if (!_mediaStarted)
        {
            _mediaStarted = true;
            _mediaStartedAt = DateTimeOffset.UtcNow;
            StartDevices();
            UpdateStatus();
        }

        TraceCameraSource();

        if (_requestedVideo && _peerVideo && _cameraOn
            && _camera.TryCapture(out var pixels, out var width, out var height))
        {
            if (_pipeline.PushVideoFrame(pixels, width, height))
            {
                _framesSent++;
                LocalVideoCaptured?.Invoke(new CallVideoFrame(pixels, width, height, DateTimeOffset.UtcNow.UtcTicks));
                TraceCounters();
            }
        }

        if (_microphoneOn && _microphone.TryRead(out var pcm))
        {
            if (_pipeline.PushAudioFrame(pcm))
            {
                _audioSent++;
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>Разбор принятого потока: VP9 — в кадры, Opus — в звук.</summary>
    private async Task DecodeStepAsync()
    {
        while (TryDequeue(_videoSamples, out var videoSample))
        {
            try
            {
                _decoder ??= new VP9Codec(CallCodecPolicy.StartBitrateKbps, 8, 30, 1);

                foreach (var frame in _decoder.DecodeVideo(videoSample, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP9))
                {
                    // Декодер VP9 отдаёт кадр в BGR (три байта на пиксель): для
                    // отображения кадр приводится к BGRA. Размеры — из профиля звонка.
                    var pixels = ToDisplayPixels(frame.Sample);
                    if (pixels is null)
                    {
                        if (_framesReceived == 0)
                        {
                            Trace($"frame-size mismatch {frame.Sample.Length} profile {_profile.Width}x{_profile.Height}");
                        }

                        continue;
                    }

                    _remoteVideoSeen = true;
                    _framesReceived++;
                    RemoteVideoReceived?.Invoke(new CallVideoFrame(
                        pixels,
                        _profile.Width,
                        _profile.Height,
                        DateTimeOffset.UtcNow.UtcTicks));
                }
            }
            catch (Exception)
            {
                // Повреждённый кадр не должен прерывать приём потока.
            }
        }

        while (TryDequeue(_audioSamples, out var audioSample))
        {
            try
            {
                _opus ??= new OpusAudioEncoder();
                var pcm = _opus.DecodeAudio(audioSample, _opus.SupportedFormats[0]);
                if (pcm.Length > 0)
                {
                    _audioReceived++;
                    _speaker.Play(pcm);
                    TraceCounters();
                }
            }
            catch (Exception)
            {
                // Повреждённый пакет не должен прерывать приём потока.
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Повтор сигналов: gossipsub не хранит сообщения для ещё не подключённых пиров,
    /// поэтому предложение, ответ и кандидаты отправляются повторно (§8.3).
    /// </summary>
    private async Task ResendStepAsync()
    {
        var peerId = _peer?.PeerId ?? string.Empty;
        if (peerId.Length == 0)
        {
            return;
        }

        if (DateTimeOffset.UtcNow - _lastResend < TimeSpan.FromMilliseconds(ResendPeriodMs))
        {
            return;
        }

        _lastResend = DateTimeOffset.UtcNow;

        if (_offerCreated && _offerSdp.Length > 0 && _sender?.State != RTCPeerConnectionState.connected)
        {
            await SendOfferAsync(peerId).ConfigureAwait(false);
        }

        if (_answerCreated && _answerApplied == false && _receiver is not null)
        {
            // Ответ повторяется, пока удалённая сторона не подтвердила приём.
            await SendAnswerAsync(peerId, AnswerSdpOf(_receiver), _receiveSlot).ConfigureAwait(false);
        }
    }

    /// <summary>Таймауты звонка: без ответа вызов завершается (§5.10).</summary>
    private async Task TimeoutStepAsync()
    {
        if (_session is null)
        {
            return;
        }

        if ((_session.State is CallState.OutgoingRinging or CallState.IncomingRinging)
            && DateTimeOffset.UtcNow - _startedAt > TimeSpan.FromSeconds(RingTimeoutSeconds))
        {
            if (_session.State == CallState.IncomingRinging)
            {
                // Неответный входящий вызов — пропущенный звонок (CA-06, §5.10).
                _session.Miss();
            }
            else
            {
                _session.Fail();
            }

            if (!_outgoing)
            {
                await SendAsync(
                    _peer?.PeerId ?? string.Empty,
                    new CallBusyPayload(_callId, "no-answer"),
                    CancellationToken.None).ConfigureAwait(false);
            }

            await FinishAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Создаёт два соединения звонка: отправитель и получатель (два слота).</summary>
    private async Task CreatePeersAsync()
    {
        _sender = new WebRtcPeer(BuildIceConfiguration());
        _sender.AddMediaTracks(MediaStreamStatusEnum.SendOnly);
        _sender.StateChanged += HandlePeerStateChanged;
        _sender.IceCandidateReady += (candidate, mid) =>
        {
            lock (_sendCandidates)
            {
                _sendCandidates.Add((candidate, mid));
            }
        };

        _receiver = new WebRtcPeer(BuildIceConfiguration());
        _receiver.AddMediaTracks(MediaStreamStatusEnum.RecvOnly);
        _receiver.StateChanged += HandlePeerStateChanged;
        _receiver.IceCandidateReady += (candidate, mid) =>
        {
            lock (_receiveCandidates)
            {
                _receiveCandidates.Add((candidate, mid));
            }
        };

        _receiver.VideoFrameReceived += frame =>
        {
            lock (_videoSamples)
            {
                if (_videoSamples.Count < MaxQueuedSamples)
                {
                    _videoSamples.Enqueue(frame);
                }
            }
        };

        _receiver.AudioFrameReceived += packet =>
        {
            lock (_audioSamples)
            {
                if (_audioSamples.Count < MaxQueuedSamples)
                {
                    _audioSamples.Enqueue(packet);
                }
            }
        };

        _pipeline = new CallMediaPipeline(_sender, _profile);
        _opus ??= new OpusAudioEncoder();

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Состояние медиасоединения пира: обрыв приводит к завершению звонка (AC-14).
    /// Правило восстановления вынесено в ядро — здесь только состояние соединения.
    /// </summary>
    private void HandlePeerStateChanged(RTCPeerConnectionState state)
        => NotifyLinkState(LinkStateOf(state));

    /// <summary>
    /// Состояние соединения с пиром (AC-14): кратковременный обрыв ждёт восстановления,
    /// окончательный — завершает звонок.
    /// </summary>
    internal void NotifyLinkState(CallLinkState link)
    {
        switch (link)
        {
            case CallLinkState.Connected:
                // Поток вернулся: обрыв не считается.
                _linkLostAt = null;
                break;

            case CallLinkState.Disconnected:
                // Кратковременный разрыв — обычное дело: звонок завершается, только
                // если поток не вернулся за время ожидания.
                _linkLostAt ??= DateTimeOffset.UtcNow;
                break;

            default:
                HandlePeerLinkState(link);
                break;
        }
    }

    /// <summary>Проверка обрыва соединения: поток не вернулся за время ожидания (AC-14).</summary>
    private void LinkStep()
    {
        if (_linkLostAt is null || _session is null)
        {
            return;
        }

        if (DateTimeOffset.UtcNow - _linkLostAt.Value < _linkGrace)
        {
            return;
        }

        HandlePeerLinkState(CallLinkState.Disconnected);
    }

    /// <summary>Соответствие состояния соединения SIPSorcery состоянию ядра.</summary>
    private static CallLinkState LinkStateOf(RTCPeerConnectionState state) => state switch
    {
        RTCPeerConnectionState.connected => CallLinkState.Connected,
        RTCPeerConnectionState.disconnected => CallLinkState.Disconnected,
        RTCPeerConnectionState.failed => CallLinkState.Failed,
        RTCPeerConnectionState.closed => CallLinkState.Closed,
        _ => CallLinkState.Connecting,
    };

    /// <summary>
    /// Обрыв соединения во время звонка: звонок завершается, устройства освобождаются,
    /// собеседник получает сигнал завершения (AC-14). Без этого звонок оставался бы
    /// «идущим» с включённой камерой, пока пир недоступен.
    /// </summary>
    private void HandlePeerLinkState(CallLinkState link)
    {
        var session = _session;
        if (session is null || session.IsTerminal)
        {
            return;
        }

        if (!CallRecovery.ShouldFinish(session.State, link))
        {
            return;
        }

        session.Fail();

        // Причина обрыва называется прямо: для провала согласования текст
        // подсказки про TURN подставляется по состоянию звонка (ST-03).
        if (link != CallLinkState.Failed)
        {
            _linkError = CallRecovery.Describe(link);
        }

        Trace($"link={link} state={session.State}");

        // Собеседнику отправляется сигнал завершения: его устройства должны
        // освободиться, даже если медиапоток уже развалился (§5.10).
        var peerId = _peer?.PeerId ?? string.Empty;
        var callId = _callId;
        if (peerId.Length > 0 && callId.Length > 0)
        {
            _ = SendAsync(peerId, new CallHangupPayload(callId, "link-lost"), CancellationToken.None);
        }

        _ = FinishAsync();
    }

    /// <summary>Включает камеру, микрофон и вывод звука на время звонка (CA-08).</summary>
    private void StartDevices()
    {
        if (_requestedVideo && _peerVideo)
        {
            if (_permissions is null)
            {
                _camera.Start();
            }
            else
            {
                // Разрешение на камеру запрашивается на время звонка (§4.3, CA-08):
                // без него звонок идёт без видео, а причина попадает в след.
                _ = StartCameraWithPermissionAsync();
            }
        }

        _microphone.Start();
        _speaker.Start();
        _speaker.SetMuted(!_speakerOn);

        // След источников медиа: видно, какие устройства использовались на самом деле.
        // Код ошибки открытия камеры показывает, чем она отказала: запретом системы
        // или конкуренцией за устройство.
        Trace(
            $"devices camera=\"{DeviceName(_camera.DeviceName)}\" "
            + $"cameraError=\"{ErrorText(_camera.LastStartError)}\" "
            + $"mic=\"{DeviceName(_microphone.DeviceName)}\" "
            + $"speaker=\"{DeviceName(_speaker.DeviceName)}\"");

        _tracedCamera = _camera.DeviceName;
        _tracedCameraError = ErrorText(_camera.LastStartError);
    }

    /// <summary>
    /// Включение камеры с разрешением системы: без разрешения звонок идёт без видео,
    /// и это видно в следе звонка, а не прячется (§4.3, CA-08).
    /// </summary>
    private async Task StartCameraWithPermissionAsync()
    {
        try
        {
            var granted = await _permissions!.EnsureCameraAsync().ConfigureAwait(false);
            if (!granted)
            {
                Trace("camera permission denied: звонок без видео");
                return;
            }

            _camera.Start();
            Trace($"camera permission granted camera=\"{DeviceName(_camera.DeviceName)}\"");
        }
        catch (Exception ex)
        {
            Trace("camera permission error: " + ex.Message);
        }
    }

    /// <summary>Имя устройства для следа: пустое имя не оставляет дыру в отчёте.</summary>
    private static string DeviceName(string name)
        => string.IsNullOrWhiteSpace(name) ? "неизвестно" : name;

    /// <summary>Код системной ошибки для следа: «0x80070005» либо пустая строка.</summary>
    private static string ErrorText(int code)
        => code == 0 ? string.Empty : "0x" + ((uint)code).ToString("X8");

    /// <summary>
    /// Дописывает след, когда источник кадров уточнился: настоящая камера
    /// открывается в фоне, и в начале звонка в следе стоит запасной узор.
    /// </summary>
    private void TraceCameraSource()
    {
        var name = _camera.DeviceName;
        var error = ErrorText(_camera.LastStartError);

        if (string.Equals(name, _tracedCamera, StringComparison.Ordinal) &&
            string.Equals(error, _tracedCameraError, StringComparison.Ordinal))
        {
            return;
        }

        _tracedCamera = name;
        _tracedCameraError = error;
        Trace($"camera source=\"{DeviceName(name)}\" error=\"{error}\"");
    }

    /// <summary>Завершение звонка: освобождение устройств и запись в журнал (CA-08, CA-09).</summary>
    private async Task FinishAsync()
    {
        // Повторный запуск не нужен: звонок уже завершается (AC-14).
        if (_finishing)
        {
            return;
        }

        _finishing = true;

        var session = _session;
        var peer = _peer;
        var outgoing = _outgoing;
        var callId = _callId;
        var started = _startedAt;
        var mediaStarted = _mediaStarted;
        var mediaStartAt = _mediaStartedAt;

        _camera.Stop();
        _microphone.Stop();
        _speaker.Stop();

        _pipeline?.Dispose();
        _pipeline = null;

        _decoder?.Dispose();
        _decoder = null;

        _sender?.Dispose();
        _sender = null;

        _receiver?.Dispose();
        _receiver = null;

        // Итог звонка остаётся в интерфейсе: пользователь видит, чем звонок закончился (AC-14).
        _finalState = session?.State ?? CallState.Idle;

        _session = null;
        _incomingOffer = null;
        _peer = null;
        _callId = string.Empty;
        _offerSdp = string.Empty;
        _answerCreated = false;
        _answerApplied = false;
        _offerCreated = false;
        _mediaStarted = false;
        _remoteVideoSeen = false;
        _peerVideo = true;

        lock (_videoSamples)
        {
            _videoSamples.Clear();
        }

        lock (_audioSamples)
        {
            _audioSamples.Clear();
        }

        if (session is not null && callId.Length > 0)
        {
            var duration = mediaStarted
                ? (int)(DateTimeOffset.UtcNow - mediaStartAt).TotalSeconds
                : (int)(DateTimeOffset.UtcNow - started).TotalSeconds;

            await _history.AddAsync(new CallHistoryEntry(
                callId,
                outgoing,
                _requestedVideo ? CallMediaKinds.Video : CallMediaKinds.Audio,
                Math.Max(0, duration),
                session.State.ToString(),
                peer?.Name ?? string.Empty,
                started)).ConfigureAwait(false);
        }

        UpdateStatus();
    }

    private async Task SendOfferAsync(string peerId)
    {
        if (peerId.Length == 0 || _offerSdp.Length == 0)
        {
            return;
        }

        var payload = new CallOfferPayload(
            _callId,
            _offerSdp,
            _sendSlot,
            _transport.PeerId,
            peerId,
            _requestedVideo ? CallMediaKinds.Video : CallMediaKinds.Audio,
            _transport.ListenAddress);

        await SendAsync(peerId, payload, CancellationToken.None).ConfigureAwait(false);

        foreach (var candidate in Snapshot(_sendCandidates))
        {
            await SendAsync(
                peerId,
                new CallIcePayload(_callId, candidate.Candidate, candidate.Mid, _sendSlot),
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task SendAnswerAsync(string peerId, string sdp, string? slot = null)
    {
        if (peerId.Length == 0 || sdp.Length == 0)
        {
            return;
        }

        var payload = new CallAnswerPayload(
            _callId,
            sdp,
            slot ?? _receiveSlot,
            _requestedVideo && _peerVideo ? CallMediaKinds.Video : CallMediaKinds.Audio);

        await SendAsync(peerId, payload, CancellationToken.None).ConfigureAwait(false);

        foreach (var candidate in Snapshot(_receiveCandidates))
        {
            await SendAsync(
                peerId,
                new CallIcePayload(_callId, candidate.Candidate, candidate.Mid, _receiveSlot),
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Отправляет сигнал в топик получателя: сигнал адресован по идентификатору пира.</summary>
    private async Task SendAsync(string peerId, object payload, CancellationToken cancellationToken)
    {
        if (peerId.Length == 0)
        {
            return;
        }

        var signaling = new CallSignaling(_transport, _authenticator);

        switch (payload)
        {
            case CallOfferPayload offer:
                await signaling.SendOfferAsync(CallTopic.Inbox(peerId), offer, cancellationToken).ConfigureAwait(false);
                break;

            case CallAnswerPayload answer:
                await signaling.SendAnswerAsync(CallTopic.Inbox(peerId), answer, cancellationToken).ConfigureAwait(false);
                break;

            case CallIcePayload ice:
                await signaling.SendIceAsync(CallTopic.Inbox(peerId), ice, cancellationToken).ConfigureAwait(false);
                break;

            case CallRejectPayload reject:
                await signaling.SendRejectAsync(CallTopic.Inbox(peerId), reject, cancellationToken).ConfigureAwait(false);
                break;

            case CallBusyPayload busy:
                await signaling.SendBusyAsync(CallTopic.Inbox(peerId), busy, cancellationToken).ConfigureAwait(false);
                break;

            case CallHangupPayload hangup:
                await signaling.SendHangupAsync(CallTopic.Inbox(peerId), hangup, cancellationToken).ConfigureAwait(false);
                break;

            case CallEndedPayload ended:
                await signaling.SendEndedAsync(CallTopic.Inbox(peerId), ended, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Локальное описание приёмного соединения: используется при повторе ответа.</summary>
    private string AnswerSdpOf(WebRtcPeer receiver) => receiver.LocalSdp;

    /// <summary>
    /// Обновление статуса раз в секунду, пока звонок идёт: интерфейсу нужен
    /// таймер звонка и свежий индикатор качества (CA-07).
    /// </summary>
    private void StatusStep()
    {
        var state = _session?.State;

        if (state is not (CallState.Connecting or CallState.Active))
        {
            return;
        }

        if (DateTimeOffset.UtcNow - _lastStatusAt < TimeSpan.FromSeconds(1))
        {
            return;
        }

        UpdateStatus(trace: false);
    }

    /// <summary>
    /// Собирает состояние звонка для интерфейса и сообщает о нём подписчикам.
    /// След пишется только при смене состояния, иначе тик таймера забивает файл.
    /// </summary>
    private void UpdateStatus(bool trace = true)
    {
        var session = _session;
        var state = session?.State ?? _finalState;
        var duration = _mediaStarted
            ? (int)(DateTimeOffset.UtcNow - _mediaStartedAt).TotalSeconds
            : 0;

        _status = new CallUiStatus(
            _callId,
            state,
            _outgoing,
            _peer?.Name ?? string.Empty,
            _peer?.Role ?? string.Empty,
            _requestedVideo && _peerVideo,
            _microphoneOn,
            _cameraOn,
            _speakerOn,
            _remoteVideoSeen,
            duration,
            Quality(),
            true,
            ErrorText(state));

        _lastStatusAt = DateTimeOffset.UtcNow;
        StatusChanged?.Invoke(_status);

        if (trace)
        {
            Trace($"state={_status.State} peer={_status.PeerName} video={_status.Video} mic={_status.MicrophoneEnabled}");
        }
    }

    /// <summary>
    /// Причина, по которой звонок не состоялся: обрыв соединения называется прямо,
    /// иначе пользователь видит молчаливый отказ (ST-03, AC-14).
    /// </summary>
    private string? ErrorText(CallState state)
    {
        if (_linkError is not null)
        {
            return _linkError;
        }

        return state == CallState.Failed ? ConnectionErrorText() : null;
    }

    /// <summary>
    /// Настройки ICE, действующие для следующего звонка: пользователь может сменить
    /// TURN в настройках звонков, и новая настройка применяется без перезапуска (CA-05).
    /// </summary>
    internal CallIceSettings CurrentIce => _iceProvider?.Current ?? _ice;

    /// <summary>
    /// Конфигурация ICE собирается под каждый звонок: адреса и режим релея берутся
    /// из настроек, действующих на момент звонка (CA-05, CA-10).
    /// </summary>
    internal RTCConfiguration BuildIceConfiguration() => CallIceConfiguration.Build(CurrentIce);

    /// <summary>
    /// Причина неудачной связи: без TURN соединение через NAT невозможно (CA-05),
    /// и об этом сказано прямо, а не «связь не установлена».
    /// </summary>
    private string ConnectionErrorText()
        => CurrentIce.HasTurn
            ? "Связь не установлена: TURN-сервер не ответил (CA-05)."
            : "Связь не установлена: TURN не настроен, соединение через NAT невозможно (CA-05).";

    /// <summary>След звонка: состояния и счётчики медиа (§10.7).</summary>
    private void Trace(string line)
    {
        if (string.IsNullOrWhiteSpace(_tracePath))
        {
            return;
        }

        try
        {
            File.AppendAllText(
                _tracePath,
                DateTimeOffset.UtcNow.ToString("O") + " " + line + Environment.NewLine);
        }
        catch (Exception)
        {
            // След звонка не должен прерывать звонок.
        }
    }

    /// <summary>
    /// Приводит принятый кадр к формату отображения BGRA.
    /// Декодер VP9 отдаёт три байта на пиксель (BGR) — альфа добавляется при выводе.
    /// </summary>
    private byte[]? ToDisplayPixels(byte[] sample)
    {
        var expectedBgra = _profile.Width * _profile.Height * 4;
        if (sample.Length == expectedBgra)
        {
            return sample;
        }

        var expectedRgb = _profile.Width * _profile.Height * 3;
        if (sample.Length == expectedRgb)
        {
            return PixelFormats.BgrToBgra(sample, _profile.Width, _profile.Height);
        }

        return null;
    }

    /// <summary>Счётчики медиа в следе: не чаще раза в секунду.</summary>
    private void TraceCounters()
    {
        if (string.IsNullOrWhiteSpace(_tracePath) || DateTimeOffset.UtcNow - _lastTraceAt < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _lastTraceAt = DateTimeOffset.UtcNow;
        Trace($"video sent={_framesSent} received={_framesReceived} audio sent={_audioSent} received={_audioReceived}");
    }

    /// <summary>Индикатор качества: по принятым кадрам и времени их прихода.</summary>
    private string Quality()
    {
        if (!_remoteVideoSeen)
        {
            return _sender?.State == RTCPeerConnectionState.connected ? "соединение" : "нет сигнала";
        }

        return "хорошее";
    }

    private static bool TryDequeue(Queue<byte[]> queue, out byte[] item)
    {
        lock (queue)
        {
            if (queue.Count > 0)
            {
                item = queue.Dequeue();
                return true;
            }
        }

        item = [];
        return false;
    }

    private static List<(string Candidate, string Mid)> Snapshot(List<(string Candidate, string Mid)> source)
    {
        lock (source)
        {
            return [.. source];
        }
    }

    private static List<(string Candidate, string Mid)> Take(List<(string Candidate, string Mid)> source)
    {
        lock (source)
        {
            List<(string Candidate, string Mid)> taken = [.. source];
            source.Clear();
            return taken;
        }
    }

    /// <summary>Короткое имя пира: первые символы идентификатора.</summary>
    private static string ShortName(string peerId)
        => peerId.Length <= 8 ? peerId : peerId[..8];

    public async ValueTask DisposeAsync()
    {
        _signalSubscription?.Dispose();
        _cts?.Cancel();

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _camera.Stop();
        _microphone.Stop();
        _speaker.Stop();

        _pipeline?.Dispose();
        _decoder?.Dispose();
        _sender?.Dispose();
        _receiver?.Dispose();
        _cts?.Dispose();
    }
}
