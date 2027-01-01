using SIPSorcery.Net;
using SIPSorcery.VP9;
using SIPSorceryMedia.Abstractions;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Core.Media;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Сетевой звонок 1:1 между двумя экземплярами приложения (§5.10).
/// Медиа двустороннее: у каждой стороны два соединения — отправитель (SendOnly)
/// и получатель (RecvOnly). Слот «a» несёт медиа от вызывающего к вызываемому,
/// слот «b» — от вызываемого к вызывающему; каждый сигнал называет свой слот.
/// Сигналинг идёт по существующему P2P-каналу (call.offer / call.answer / call.ice /
/// call.hangup / call.ended), медиа — напрямую по WebRTC с DTLS-SRTP.
/// Каждая сторона пишет принятый поток в контейнер WebM (VP9 + Opus).
/// </summary>
public sealed class NetworkCallScenario : INetworkCallService
{
    private readonly INetworkSyncTransport _transport;
    private readonly ICallSignalAuthenticator _authenticator;
    private readonly SIPSorcery.Net.RTCConfiguration _iceConfiguration;

    public NetworkCallScenario(
        INetworkSyncTransport transport,
        ICallSignalAuthenticator authenticator,
        CallIceSettings? ice = null)
    {
        _transport = transport;
        _authenticator = authenticator;
        _iceConfiguration = CallIceConfiguration.Build(ice ?? CallIceSettings.Empty);
    }

    public async Task<NetworkCallReport> RunAsync(
        NetworkCallRequest request,
        CancellationToken cancellationToken = default)
    {
        var signaling = new CallSignaling(_transport, _authenticator);
        var isCaller = request.Role == CallScenarioRole.Caller;

        // Сигналинг идёт по каналу личных диалогов: каждый узел слушает свой входящий
        // топик, сигналы адресуются по идентификатору пира получателя (CA-03, §8.3).
        var ownPeerId = _transport.PeerId;
        var peerPeerId = request.PeerId;
        var signalTopic = string.IsNullOrEmpty(peerPeerId) ? request.ChannelId : CallTopic.Inbox(peerPeerId);

        // Узел слушает свой входящий топик и топик собеседника: сигнал приходит
        // без предварительного знакомства с адресом пира.
        _transport.SubscribeChannel(CallTopic.Inbox(ownPeerId));
        if (!string.IsNullOrEmpty(peerPeerId))
        {
            _transport.SubscribeChannel(CallTopic.Inbox(peerPeerId));
        }

        // Слоты соединений (§5.10): «a» — медиа от вызывающего к вызываемому,
        // «b» — от вызываемого к вызывающему. Движок ведёт по одной видеодорожке
        // и одной аудиодорожке на соединение, поэтому каждое направление медиа
        // идёт по своему слоту.
        var sendSlot = isCaller ? CallSlots.ToCallee : CallSlots.ToCaller;
        var receiveSlot = isCaller ? CallSlots.ToCaller : CallSlots.ToCallee;

        using var sender = new WebRtcPeer(_iceConfiguration);
        using var receiver = new WebRtcPeer(_iceConfiguration);
        sender.AddMediaTracks(MediaStreamStatusEnum.SendOnly);
        receiver.AddMediaTracks(MediaStreamStatusEnum.RecvOnly);

        // Кандидаты ICE каждого слота помечаются слотом: они относятся к своему соединению.
        var sendCandidates = new List<(string Candidate, string Mid)>();
        var receiveCandidates = new List<(string Candidate, string Mid)>();
        sender.IceCandidateReady += (candidate, mid) =>
        {
            lock (sendCandidates)
            {
                sendCandidates.Add((candidate, mid));
            }
        };

        receiver.IceCandidateReady += (candidate, mid) =>
        {
            lock (receiveCandidates)
            {
                receiveCandidates.Add((candidate, mid));
            }
        };

        // Принятый поток пишется в контейнер как есть: без перекодирования.
        var sink = new WebmWriter(request.Width, request.Height, request.FrameRate);
        var receivedAt = DateTimeOffset.UtcNow;
        var videoReceived = 0;
        var audioReceived = 0;
        var firstFrameBytes = 0;

        // Образцы принятого потока разбираются в основном потоке: кодировщик
        // и декодировщик VP9 не должны работать одновременно.
        var videoSamples = new Queue<byte[]>();
        var audioSamples = new Queue<byte[]>();

        receiver.VideoFrameReceived += frame =>
        {
            Interlocked.Increment(ref videoReceived);
            var ts = (int)(DateTimeOffset.UtcNow - receivedAt).TotalMilliseconds;

            // Первый байт кадра VP9: бит 0 — тип кадра (0 — ключевой).
            var isKeyFrame = frame.Length > 0 && (frame[0] & 0x01) == 0;
            lock (sink)
            {
                sink.WriteVideoFrame(frame, ts, isKeyFrame);
            }

            if (firstFrameBytes == 0)
            {
                firstFrameBytes = frame.Length;
            }

            lock (videoSamples)
            {
                if (videoSamples.Count < 8)
                {
                    videoSamples.Enqueue(frame);
                }
            }
        };

        receiver.AudioFrameReceived += packet =>
        {
            Interlocked.Increment(ref audioReceived);
            var ts = (int)(DateTimeOffset.UtcNow - receivedAt).TotalMilliseconds;
            lock (sink)
            {
                sink.WriteAudioPacket(packet, ts);
            }

            lock (audioSamples)
            {
                if (audioSamples.Count < 8)
                {
                    audioSamples.Enqueue(packet);
                }
            }
        };

        // Идентификатор вызова задаёт вызывающий: вторая сторона принимает его из предложения.
        var callId = isCaller ? "call-" + Guid.NewGuid().ToString("N") : string.Empty;
        CallSession? session = null;
        if (isCaller)
        {
            session = new CallSession(callId, outgoing: true);
            session.Ring();
        }

        // Декодеры живут до конца звонка: принятые кадры и пакеты проверяются как VP9 и Opus.
        VP9Codec? decoder = null;
        var opus = new OpusAudioEncoder();

        // Конвейер отправки: кадры идут по своему слоту в обе стороны.
        CallMediaPipeline? pipeline = null;
        IDisposable? source = null;
        IScreenSource? screen = null;
        short[]? tone = null;

        string? offerSdp = null;
        string? answerSdp = null;
        var offerCreated = false;
        var answerCreated = false;
        var answerApplied = false;
        var senderConnected = false;
        var receiverConnected = false;
        var slotsConnected = 0;
        var secure = false;
        var sessionAccepted = false;
        var sessionConnected = false;
        var mediaStartedAt = (DateTimeOffset?)null;
        var hangupSentAt = (DateTimeOffset?)null;
        var endedSentAt = (DateTimeOffset?)null;
        var refusalSentAt = (DateTimeOffset?)null;

        var offersSent = 0;
        var answersSent = 0;
        var iceSent = 0;
        var signalsReceived = 0;
        var hangupsSent = 0;
        var endsSent = 0;
        var rejectSent = false;
        var rejectReceived = false;
        var busySent = false;
        var busyReceived = false;
        var hangupReceived = false;
        var endedReceived = false;
        var terminalReason = string.Empty;
        var framesSent = 0;
        var audioSent = 0;
        var videoDecoded = 0;
        var audioDecoded = 0;
        var decodeError = string.Empty;

        // Кандидаты, пришедшие раньше удалённого описания, ждут своей очереди.
        var appliedCandidates = new HashSet<string>(StringComparer.Ordinal);
        var pendingSendCandidates = new List<(string Candidate, string Mid)>();
        var pendingReceiveCandidates = new List<(string Candidate, string Mid)>();

        if (isCaller)
        {
            // Слот отправки вызывающего: предложение по первому слоту.
            offerSdp = await sender.CreateOfferAsync().ConfigureAwait(false);
            offerCreated = true;
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(request.TimeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            // 1. Приём сигналов.
            foreach (var signal in await signaling.ReceiveAsync(cancellationToken).ConfigureAwait(false))
            {
                signalsReceived++;

                switch (signal)
                {
                    // Предложение по слоту приёма: мы на него отвечаем.
                    case CallOfferSignal offer when offer.Payload.Slot == receiveSlot
                        && !answerCreated && !rejectSent && !busySent
                        && (isCaller || callId.Length == 0 || offer.Payload.CallId == callId):
                        if (!isCaller && session is null)
                        {
                            // Вызывающий задаёт идентификатор вызова и профиль (§5.10).
                            callId = offer.Payload.CallId;
                            session = new CallSession(callId, outgoing: false);
                            session.Ring();

                            if (request.ResponseMode == CallResponseMode.Reject)
                            {
                                // Отказ: звонок не состоится (§5.10).
                                session.Reject();
                                refusalSentAt = DateTimeOffset.UtcNow;
                                rejectSent = true;
                                await signaling.SendRejectAsync(
                                    signalTopic,
                                    new CallRejectPayload(callId, "declined"),
                                    cancellationToken).ConfigureAwait(false);
                                break;
                            }

                            if (request.ResponseMode == CallResponseMode.Busy)
                            {
                                // Вызываемый занят: звонок не состоится (§5.10).
                                session.Busy();
                                refusalSentAt = DateTimeOffset.UtcNow;
                                busySent = true;
                                await signaling.SendBusyAsync(
                                    signalTopic,
                                    new CallBusyPayload(callId, "busy"),
                                    cancellationToken).ConfigureAwait(false);
                                break;
                            }
                        }
                        else if (callId.Length > 0 && offer.Payload.CallId != callId)
                        {
                            // Чужой вызов: игнорируем.
                            break;
                        }

                        // Ответ на предложение по слоту приёма.
                        answerSdp = await receiver.CreateAnswerAsync(offer.Payload.Sdp).ConfigureAwait(false);
                        answerCreated = true;
                        Accept(session, ref sessionAccepted);

                        // Кандидаты слота приёма применимы теперь: описание удалённой стороны задано.
                        foreach (var candidate in Take(pendingReceiveCandidates))
                        {
                            receiver.AddIceCandidate(candidate.Candidate, candidate.Mid);
                        }

                        // Отправитель своего слота предлагает свой поток: у вызывающего
                        // это первый слот, у вызываемого — второй.
                        if (!offerCreated)
                        {
                            offerSdp = await sender.CreateOfferAsync().ConfigureAwait(false);
                            offerCreated = true;
                        }

                        break;

                    // Ответ на наше предложение по слоту отправки.
                    case CallAnswerSignal answer when answer.Payload.Slot == sendSlot
                        && callId.Length > 0 && answer.Payload.CallId == callId
                        && !answerApplied:
                        sender.SetRemoteAnswer(answer.Payload.Sdp);
                        answerApplied = true;
                        Accept(session, ref sessionAccepted);

                        foreach (var candidate in Take(pendingSendCandidates))
                        {
                            sender.AddIceCandidate(candidate.Candidate, candidate.Mid);
                        }

                        break;

                    // Кандидат ICE относится к своему слоту.
                    case CallIceSignal ice when callId.Length > 0
                        && ice.Payload.CallId == callId
                        && appliedCandidates.Add(ice.Payload.Slot + ":" + ice.Payload.Candidate):
                        if (ice.Payload.Slot == sendSlot)
                        {
                            if (answerApplied)
                            {
                                sender.AddIceCandidate(ice.Payload.Candidate, ice.Payload.Mid);
                            }
                            else
                            {
                                lock (pendingSendCandidates)
                                {
                                    pendingSendCandidates.Add((ice.Payload.Candidate, ice.Payload.Mid));
                                }
                            }
                        }
                        else if (ice.Payload.Slot == receiveSlot)
                        {
                            if (answerCreated)
                            {
                                receiver.AddIceCandidate(ice.Payload.Candidate, ice.Payload.Mid);
                            }
                            else
                            {
                                lock (pendingReceiveCandidates)
                                {
                                    pendingReceiveCandidates.Add((ice.Payload.Candidate, ice.Payload.Mid));
                                }
                            }
                        }

                        break;

                    // Собеседник завершил звонок (§5.10).
                    case CallHangupSignal hangup when callId.Length > 0 && hangup.Payload.CallId == callId:
                        hangupReceived = true;
                        session?.RemoteHangup();
                        break;

                    // Подтверждение завершения от собеседника (§5.10).
                    case CallEndedSignal ended when callId.Length > 0 && ended.Payload.CallId == callId:
                        endedReceived = true;
                        session?.ConfirmEnded();
                        break;

                    // Отказ собеседника: звонок не состоится (§5.10).
                    case CallRejectSignal reject when callId.Length > 0 && reject.Payload.CallId == callId:
                        rejectReceived = true;
                        terminalReason = reject.Payload.Reason;
                        session?.RemoteReject();
                        break;

                    // Собеседник занят: звонок не состоится (§5.10).
                    case CallBusySignal busy when callId.Length > 0 && busy.Payload.CallId == callId:
                        busyReceived = true;
                        terminalReason = busy.Payload.Reason;
                        session?.RemoteBusy();
                        break;
                }
            }

            // 2. Повторная отправка сигналов: gossipsub не хранит сообщения
            // для ещё не подключённых пиров, поэтому предложение, ответ и кандидаты
            // отправляются повторно.
            if (offerSdp is not null && offerCreated && !senderConnected)
            {
                await signaling.SendOfferAsync(
                    signalTopic,
                    new CallOfferPayload(
                        callId,
                        offerSdp,
                        sendSlot,
                        ownPeerId,
                        peerPeerId,
                        CallMediaKinds.Video,
                        _transport.ListenAddress),
                    cancellationToken).ConfigureAwait(false);
                offersSent++;

                foreach (var candidate in Snapshot(sendCandidates))
                {
                    await signaling.SendIceAsync(
                        signalTopic,
                        new CallIcePayload(callId, candidate.Candidate, candidate.Mid, sendSlot),
                        cancellationToken).ConfigureAwait(false);
                    iceSent++;
                }
            }

            if (answerSdp is not null && answerCreated && !receiverConnected)
            {
                await signaling.SendAnswerAsync(
                    signalTopic,
                    new CallAnswerPayload(callId, answerSdp, receiveSlot),
                    cancellationToken).ConfigureAwait(false);
                answersSent++;

                foreach (var candidate in Snapshot(receiveCandidates))
                {
                    await signaling.SendIceAsync(
                        signalTopic,
                        new CallIcePayload(callId, candidate.Candidate, candidate.Mid, receiveSlot),
                        cancellationToken).ConfigureAwait(false);
                    iceSent++;
                }
            }

            // Отказ и занятость повторяются: gossipsub не гарантирует доставку.
            if (refusalSentAt is not null && !isCaller)
            {
                if (rejectSent)
                {
                    await signaling.SendRejectAsync(
                        signalTopic,
                        new CallRejectPayload(callId, "declined"),
                        cancellationToken).ConfigureAwait(false);
                }
                else if (busySent)
                {
                    await signaling.SendBusyAsync(
                        signalTopic,
                        new CallBusyPayload(callId, "busy"),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            // 3. Состояние соединений: их два — по одному на направление медиа.
            if (!senderConnected && sender.State == RTCPeerConnectionState.connected)
            {
                senderConnected = true;
            }

            if (!receiverConnected && receiver.State == RTCPeerConnectionState.connected)
            {
                receiverConnected = true;
            }

            slotsConnected = (senderConnected ? 1 : 0) + (receiverConnected ? 1 : 0);
            secure = sender.IsSecure && receiver.IsSecure;

            // Звонок активен, когда подняты оба направления медиа.
            if (senderConnected && receiverConnected && !sessionConnected)
            {
                sessionConnected = true;
                session?.Connect();
            }

            // Медиафаза начинается, когда своя отправка доступна.
            // Обратное направление поднимается независимо: второй слот
            // предлагает собеседник сразу после ответа на первый.
            if (mediaStartedAt is null && senderConnected)
            {
                mediaStartedAt = DateTimeOffset.UtcNow;
            }

            // 4. Медиафаза: обе стороны шлют видео и звук по своему слоту.
            if (senderConnected && hangupSentAt is null && !hangupReceived && pipeline is null)
            {
                screen = CreateSource();
                source = screen as IDisposable;
                pipeline = new CallMediaPipeline(
                    sender,
                    new CallVideoProfile(
                        request.Width,
                        request.Height,
                        request.FrameRate,
                        CallCodecPolicy.StartBitrateKbps),
                    record: false);
                tone = BuildTone();
            }

            if (senderConnected && hangupSentAt is null && !hangupReceived && pipeline is not null && tone is not null)
            {
                if (screen is not null
                    && screen.TryCapture(out var pixels)
                    && pipeline.PushVideoFrame(pixels, screen.Width, screen.Height))
                {
                    framesSent++;
                }

                if (pipeline.PushAudioFrame(tone))
                {
                    audioSent++;
                }
            }

            // Проверка принятого потока: кадры декодируются как VP9, пакеты — как Opus.
            if (videoDecoded < 3)
            {
                byte[]? sample;
                lock (videoSamples)
                {
                    sample = videoSamples.Count > 0 ? videoSamples.Dequeue() : null;
                }

                if (sample is not null)
                {
                    try
                    {
                        decoder ??= new VP9Codec(CallCodecPolicy.StartBitrateKbps, 8, 30, 1);
                        videoDecoded += decoder
                            .DecodeVideo(sample, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP9)
                            .Count();
                    }
                    catch (Exception ex)
                    {
                        // Повреждённый кадр не должен прерывать приём потока.
                        if (decodeError.Length == 0)
                        {
                            decodeError = ex.GetType().Name + ": " + ex.Message;
                        }
                    }
                }
            }

            if (audioDecoded < 3)
            {
                byte[]? sample;
                lock (audioSamples)
                {
                    sample = audioSamples.Count > 0 ? audioSamples.Dequeue() : null;
                }

                if (sample is not null)
                {
                    try
                    {
                        var pcm = opus.DecodeAudio(sample, opus.SupportedFormats[0]);
                        if (pcm.Length > 0)
                        {
                            audioDecoded++;
                        }
                    }
                    catch (Exception)
                    {
                        // Повреждённый пакет не должен прерывать приём потока.
                    }
                }
            }

            // 5. Завершение звонка: инициатор сообщает об окончании медиафазы (§5.10).
            // Обратное направление поднимается независимо, поэтому медиафаза
            // отсчитывается с момента своей отправки; если обратное направление
            // так и не поднялось, звонок завершается с удвоенным ожиданием.
            var mediaElapsed = mediaStartedAt is null
                ? 0
                : (DateTimeOffset.UtcNow - mediaStartedAt.Value).TotalSeconds;
            var bothDirections = senderConnected && receiverConnected;
            if (mediaStartedAt is not null
                && isCaller
                && hangupSentAt is null
                && (mediaElapsed >= request.DurationSeconds
                    || (!bothDirections && mediaElapsed >= request.DurationSeconds * 2)))
            {
                hangupSentAt = DateTimeOffset.UtcNow;
                session?.Hangup();
                await signaling.SendHangupAsync(
                    signalTopic,
                    new CallHangupPayload(callId, "media-finished"),
                    cancellationToken).ConfigureAwait(false);
                hangupsSent++;
            }

            // Повтор сигнала завершения, пока подтверждение не пришло.
            if (hangupSentAt is not null && !endedReceived && isCaller)
            {
                await signaling.SendHangupAsync(
                    signalTopic,
                    new CallHangupPayload(callId, "media-finished"),
                    cancellationToken).ConfigureAwait(false);
                hangupsSent++;
            }

            // 6. Вторая сторона подтверждает завершение (§5.10).
            if (hangupReceived && !isCaller && endedSentAt is null)
            {
                endedSentAt = DateTimeOffset.UtcNow;
                session?.ConfirmEnded();
                await signaling.SendEndedAsync(
                    signalTopic,
                    new CallEndedPayload(callId),
                    cancellationToken).ConfigureAwait(false);
                endsSent++;
            }

            if (endedSentAt is not null && !isCaller)
            {
                // Подтверждение повторяется: gossipsub не гарантирует доставку.
                await signaling.SendEndedAsync(
                    signalTopic,
                    new CallEndedPayload(callId),
                    cancellationToken).ConfigureAwait(false);
                endsSent++;
            }

            // 7. Выход: вызывающий — после подтверждения, вызываемый — после повторов подтверждения.
            if (isCaller)
            {
                if (endedReceived || rejectReceived || busyReceived)
                {
                    break;
                }

                if (hangupSentAt is not null && DateTimeOffset.UtcNow - hangupSentAt.Value > TimeSpan.FromSeconds(15))
                {
                    break;
                }
            }
            else if (rejectSent || busySent)
            {
                // Отказ или занятость отправлены: ждём, пока вторая сторона примет сигнал.
                if (refusalSentAt is not null && DateTimeOffset.UtcNow - refusalSentAt.Value > TimeSpan.FromSeconds(3))
                {
                    break;
                }
            }
            else if (hangupReceived
                     && endedSentAt is not null
                     && DateTimeOffset.UtcNow - endedSentAt.Value > TimeSpan.FromSeconds(3))
            {
                break;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        byte[] recorded;
        lock (sink)
        {
            recorded = sink.ToArray();
        }

        var validation = MediaValidator.ValidateVideo(recorded);

        // Запись есть только когда медиа действительно принималось.
        var hasMedia = Volatile.Read(ref videoReceived) > 0;
        if (hasMedia && !string.IsNullOrWhiteSpace(request.WebmPath))
        {
            var directory = Path.GetDirectoryName(request.WebmPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllBytesAsync(request.WebmPath, recorded, cancellationToken).ConfigureAwait(false);
        }

        decoder?.Dispose();
        pipeline?.Dispose();
        source?.Dispose();

        return new NetworkCallReport(
            request.Role,
            request.ResponseMode,
            _transport.PeerId,
            _transport.ListenAddress,
            request.ChannelId,
            slotsConnected == 2,
            slotsConnected,
            secure,
            offersSent,
            answersSent,
            iceSent,
            signalsReceived,
            framesSent,
            Volatile.Read(ref videoReceived),
            audioSent,
            Volatile.Read(ref audioReceived),
            videoDecoded,
            audioDecoded,
            decodeError.Length == 0 ? null : decodeError,
            firstFrameBytes,
            hangupsSent,
            endsSent,
            hangupReceived,
            endedReceived,
            rejectSent,
            rejectReceived,
            busySent,
            busyReceived,
            terminalReason.Length == 0 ? null : terminalReason,
            session?.State.ToString() ?? CallState.Idle.ToString(),
            session?.Termination.ToString() ?? CallTermination.None.ToString(),
            CallCodecPolicy.VideoVp9,
            CallCodecPolicy.AudioOpus,
            request.Width,
            request.Height,
            hasMedia ? recorded.LongLength : 0,
            hasMedia && validation.Accepted,
            hasMedia ? validation.Error : null,
            hasMedia ? request.WebmPath : null,
            slotsConnected > 0 || endedReceived || rejectReceived || busyReceived || rejectSent || busySent
                ? null
                : "Соединение не установлено за отведённое время.");
    }

    /// <summary>Переход звонка в состояние «согласование» — выполняется один раз.</summary>
    private static void Accept(CallSession? session, ref bool accepted)
    {
        if (accepted || session is null)
        {
            return;
        }

        accepted = true;
        session.Accept();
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

    /// <summary>Тестовый сигнал 440 Гц: 20 мс стерео PCM по 48 кГц.</summary>
    private static short[] BuildTone()
    {
        var tone = new short[960 * 2];
        for (var i = 0; i < tone.Length; i++)
        {
            tone[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000) * 6000);
        }

        return tone;
    }

    /// <summary>Источник кадров: захват экрана на Windows, иначе — тестовый узор (§4.2).</summary>
    private static IScreenSource CreateSource()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return new WindowsScreenSource();
            }
            catch (PlatformNotSupportedException)
            {
            }
            catch (Exception)
            {
            }
        }

        return new SyntheticScreenSource(640, 360);
    }
}
