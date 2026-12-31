using SIPSorcery.Net;
using Roy.Application.Abstractions;
using Roy.Core.Calls;
using Roy.Core.Media;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Локальная проверка WebRTC-стека (PoC этапа 0, §5.10): два соединения в одном процессе,
/// захват экрана, кодирование VP9 и Opus, защищённый канал DTLS-SRTP и запись потока в WebM.
/// Это проверка стека и кодеков, а не продуктовый сценарий звонка.
/// </summary>
public sealed class LocalCallProbe : ICallMediaService
{
    public async Task<CallMediaProbeResult> RunLocalProbeAsync(CancellationToken cancellationToken = default)
    {
        IScreenSource source;
        try
        {
            source = OperatingSystem.IsWindows() ? new WindowsScreenSource() : new SyntheticScreenSource();
        }
        catch (PlatformNotSupportedException)
        {
            source = new SyntheticScreenSource();
        }

        using var owned = source as IDisposable;
        // Проверка идёт на стартовом профиле 480p (§5.10): адаптивное разрешение — этап 3.
        var profile = new CallVideoProfile(
            CallCodecPolicy.StartWidth,
            CallCodecPolicy.StartHeight,
            30,
            CallCodecPolicy.StartBitrateKbps);

        using var caller = new WebRtcPeer();
        using var callee = new WebRtcPeer();

        var received = 0;
        callee.VideoFrameReceived += _ => Interlocked.Increment(ref received);

        // Кандидаты ICE передаются напрямую: в продукте они идут сигналами call.ice (§5.10).
        caller.IceCandidateReady += (candidate, mid) => callee.AddIceCandidate(candidate, mid);
        callee.IceCandidateReady += (candidate, mid) => caller.AddIceCandidate(candidate, mid);

        caller.AddMediaTracks(MediaStreamStatusEnum.SendOnly);
        callee.AddMediaTracks(MediaStreamStatusEnum.RecvOnly);

        var offer = await caller.CreateOfferAsync().ConfigureAwait(false);
        var answer = await callee.CreateAnswerAsync(offer).ConfigureAwait(false);
        caller.SetRemoteAnswer(answer);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline
            && caller.State != RTCPeerConnectionState.connected
            && callee.State != RTCPeerConnectionState.connected)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        var connected = caller.State == RTCPeerConnectionState.connected
            && callee.State == RTCPeerConnectionState.connected;

        var sent = 0;
        using var pipeline = new CallMediaPipeline(caller, profile, record: true);

        var tone = new short[960 * 2];
        for (var i = 0; i < tone.Length; i++)
        {
            tone[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000) * 6000);
        }

        for (var frame = 0; frame < 5 && connected; frame++)
        {
            if (source.TryCapture(out var pixels)
                && pipeline.PushVideoFrame(pixels, source.Width, source.Height))
            {
                sent++;
            }

            pipeline.PushAudioFrame(tone);
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        await Task.Delay(500, cancellationToken).ConfigureAwait(false);

        var recorded = pipeline.GetRecordedFile();
        var note = "Запись не создана.";
        if (recorded is not null)
        {
            var validation = MediaValidator.ValidateVideo(recorded);
            note = validation.Accepted
                ? $"WebM {validation.Width}×{validation.Height}, {validation.VideoCodec}+{validation.AudioCodec}, {recorded.Length / 1024} КБ — принят валидатором (§5.8)."
                : $"WebM отклонён валидатором: {validation.Error}";
        }

        return new CallMediaProbeResult(
            connected && sent > 0 && received > 0,
            connected ? null : "Соединение не установлено за 30 с.",
            connected,
            caller.IsSecure && callee.IsSecure,
            sent,
            Volatile.Read(ref received),
            "VP9",
            "Opus",
            profile.Width,
            profile.Height,
            recorded?.LongLength ?? 0,
            note);
    }
}
