using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Roy.Core.Calls;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Обёртка над WebRTC-соединением (SIPSorcery 11.0.1): одно соединение на звонок 1:1,
/// защита DTLS-SRTP, ICE с trickle-кандидатами и профиль кодеков VP9 + Opus (§5.10).
/// </summary>
public sealed class WebRtcPeer : IDisposable
{
    private readonly RTCPeerConnection _peer;
    private string _localSdp = string.Empty;
    private bool _disposed;

    public WebRtcPeer(RTCConfiguration? configuration = null)
    {
        _peer = new RTCPeerConnection(configuration ?? new RTCConfiguration());

        _peer.onicecandidate += candidate =>
        {
            if (candidate?.candidate is not null)
            {
                IceCandidateReady?.Invoke(candidate.candidate, candidate.sdpMid ?? "0");
            }
        };

        _peer.onconnectionstatechange += state => StateChanged?.Invoke(state);

        _peer.OnVideoFrameReceived += (endpoint, timestamp, frame, format) => VideoFrameReceived?.Invoke(frame);
        _peer.OnAudioFrameReceived += audioFrame => AudioFrameReceived?.Invoke(audioFrame.EncodedAudio);
    }

    /// <summary>Локальный ICE-кандидат для сигналинга (§5.10).</summary>
    public event Action<string, string>? IceCandidateReady;

    /// <summary>Состояние соединения.</summary>
    public event Action<RTCPeerConnectionState>? StateChanged;

    /// <summary>Принятый видеокадр (полезная нагрузка VP9).</summary>
    public event Action<byte[]>? VideoFrameReceived;

    /// <summary>Принятый звуковой пакет (Opus).</summary>
    public event Action<byte[]>? AudioFrameReceived;

    public RTCPeerConnectionState State => _peer.connectionState;

    /// <summary>Завершено ли согласование DTLS — после этого поток зашифрован (§5.10).</summary>
    public bool IsSecure => _peer.IsDtlsNegotiationComplete;

    /// <summary>Локальное описание сессии (SDP) — для проверки профиля кодеков.</summary>
    public string LocalSdp => _localSdp;

    /// <summary>
    /// Добавляет медиадорожки: только VP9 и Opus (§5.10). Другие кодеки в предложение не попадают.
    /// Звонящий объявляет SendOnly, вызываемый — RecvOnly: иначе принимающая сторона
    /// не создаёт линию приёма и кадры не доходят.
    /// </summary>
    public void AddMediaTracks(MediaStreamStatusEnum status = MediaStreamStatusEnum.SendOnly)
    {
        var videoFormat = new VideoFormat(VideoCodecsEnum.VP9, 96, 90000, "profile-id=0");
        _peer.addTrack(new MediaStreamTrack(videoFormat, status));

        var audioFormat = new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2, "minptime=10;useinbandfec=1");
        _peer.addTrack(new MediaStreamTrack(audioFormat, status));
    }

    /// <summary>Создаёт предложение вызова.</summary>
    public async Task<string> CreateOfferAsync()
    {
        var offer = _peer.createOffer();
        await _peer.setLocalDescription(offer).ConfigureAwait(false);
        _localSdp = offer.sdp;
        return offer.sdp;
    }

    /// <summary>Принимает предложение и создаёт ответ.</summary>
    public async Task<string> CreateAnswerAsync(string remoteOfferSdp)
    {
        _peer.setRemoteDescription(new RTCSessionDescriptionInit
        {
            sdp = remoteOfferSdp,
            type = RTCSdpType.offer,
        });

        var answer = _peer.createAnswer();
        await _peer.setLocalDescription(answer).ConfigureAwait(false);
        _localSdp = answer.sdp;
        return answer.sdp;
    }

    /// <summary>Принимает ответ на свой вызов.</summary>
    public void SetRemoteAnswer(string remoteAnswerSdp)
        => _peer.setRemoteDescription(new RTCSessionDescriptionInit
        {
            sdp = remoteAnswerSdp,
            type = RTCSdpType.answer,
        });

    /// <summary>Добавляет ICE-кандидат пира.</summary>
    public void AddIceCandidate(string candidate, string mid)
        => _peer.addIceCandidate(new RTCIceCandidateInit { candidate = candidate, sdpMid = mid });

    /// <summary>Отправляет кадр VP9 в RTP.</summary>
    public bool SendVideoFrame(byte[] vp9Frame, uint durationRtpUnits)
    {
        var stream = _peer.VideoStream;
        if (stream is null)
        {
            return false;
        }

        stream.SendVideo(durationRtpUnits, vp9Frame);
        return true;
    }

    /// <summary>Отправляет пакет Opus в RTP.</summary>
    public bool SendAudioFrame(byte[] opusFrame, uint durationRtpUnits)
    {
        var stream = _peer.AudioStream;
        if (stream is null)
        {
            return false;
        }

        stream.SendAudio(durationRtpUnits, opusFrame);
        return true;
    }

    /// <summary>Запускает транспорты соединения.</summary>
    public Task StartAsync() => _peer.Start();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _peer.Close("Завершение вызова");
        _peer.Dispose();
    }
}
