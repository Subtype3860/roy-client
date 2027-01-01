using System.Collections.Concurrent;
using SIPSorcery.Net;
using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Core.Media;
using Roy.Infrastructure.Calls;
using Roy.Infrastructure.Sync;

namespace Roy.Core.Tests;

/// <summary>
/// PoC WebRTC-звонка (этап 0, §4.2, §5.10): два узла обмениваются сигналами по P2P-каналу,
/// устанавливают DTLS-SRTP-соединение и передают видео VP9 и звук Opus.
/// Захват экрана подключается как источник кадров; в тесте — детерминированный узор.
/// </summary>
public sealed class WebRtcCallPoCTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "call-" + Guid.NewGuid().ToString("N"));

    private readonly List<LibP2pSyncTransport> _transports = [];

    private readonly List<CallSignalFixture> _fixtures = [];

    public void Dispose()
    {
        foreach (var transport in _transports)
        {
            transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        foreach (var fixture in _fixtures)
        {
            fixture.Dispose();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Звонок_1_1_передаёт_vp9_и_opus_по_dtls_srtp()
    {
        var ct = TestContext.Current.CancellationToken;

        var transportA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var transportB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.AddRange([transportA, transportB]);

        foreach (var transport in _transports)
        {
            await transport.StartAsync(ct);
        }

        var channelId = "chan-" + Guid.NewGuid().ToString("N");
        transportA.SubscribeChannel(channelId);
        transportB.SubscribeChannel(channelId);
        transportB.AddPeer(transportA.ListenAddress);
        transportA.AddPeer(transportB.ListenAddress);

        var fixtureA = new CallSignalFixture(_root, "a");
        var fixtureB = new CallSignalFixture(_root, "b");
        _fixtures.AddRange([fixtureA, fixtureB]);

        var signalingA = new CallSignaling(transportA, fixtureA.Authenticator);
        var signalingB = new CallSignaling(transportB, fixtureB.Authenticator);

        using var peerA = new WebRtcPeer();
        using var peerB = new WebRtcPeer();
        peerA.AddMediaTracks(SIPSorcery.Net.MediaStreamStatusEnum.SendOnly);
        peerB.AddMediaTracks(SIPSorcery.Net.MediaStreamStatusEnum.RecvOnly);

        var callId = Guid.NewGuid().ToString("N");
        var session = new CallSession(callId, outgoing: true);
        Assert.True(session.Ring());

        // ICE-кандидаты уходят в сигналинг по P2P-каналу.
        var candidatesA = new List<CallIcePayload>();
        var candidatesB = new List<CallIcePayload>();
        peerA.IceCandidateReady += (candidate, mid) =>
        {
            lock (candidatesA)
            {
                candidatesA.Add(new CallIcePayload(callId, candidate, mid));
            }
        };
        peerB.IceCandidateReady += (candidate, mid) =>
        {
            lock (candidatesB)
            {
                candidatesB.Add(new CallIcePayload(callId, candidate, mid));
            }
        };

        var receivedVideo = new ConcurrentQueue<byte[]>();
        var receivedAudio = new ConcurrentQueue<byte[]>();
        peerB.VideoFrameReceived += frame => receivedVideo.Enqueue(frame);
        peerB.AudioFrameReceived += frame => receivedAudio.Enqueue(frame);

        var offer = await peerA.CreateOfferAsync();

        // В предложении только профиль звонка: VP9 и Opus (§5.10).
        Assert.Contains("VP9", offer, StringComparison.Ordinal);
        Assert.Contains("opus", offer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("VP8", offer, StringComparison.Ordinal);
        Assert.DoesNotContain("H264", offer, StringComparison.OrdinalIgnoreCase);

        var answered = false;
        var answerSdp = string.Empty;
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline && peerA.State != RTCPeerConnectionState.connected)
        {
            // Gossipsub не хранит сообщения для ещё не подключённых пиров:
            // предложение, ответ и кандидаты отправляются повторно.
            await signalingA.SendOfferAsync(channelId, new CallOfferPayload(callId, offer), ct);
            foreach (var candidate in Snapshot(candidatesA))
            {
                await signalingA.SendIceAsync(channelId, candidate, ct);
            }

            foreach (var signal in await signalingB.ReceiveAsync(ct))
            {
                if (signal is CallOfferSignal incoming && !answered)
                {
                    answerSdp = await peerB.CreateAnswerAsync(incoming.Payload.Sdp);
                    answered = true;
                }
                else if (signal is CallIceSignal ice)
                {
                    peerB.AddIceCandidate(ice.Payload.Candidate, ice.Payload.Mid);
                }
            }

            if (answered)
            {
                await signalingB.SendAnswerAsync(channelId, new CallAnswerPayload(callId, answerSdp), ct);
                foreach (var candidate in Snapshot(candidatesB))
                {
                    await signalingB.SendIceAsync(channelId, candidate, ct);
                }
            }

            foreach (var signal in await signalingA.ReceiveAsync(ct))
            {
                if (signal is CallAnswerSignal answer)
                {
                    peerA.SetRemoteAnswer(answer.Payload.Sdp);
                }
                else if (signal is CallIceSignal ice)
                {
                    peerA.AddIceCandidate(ice.Payload.Candidate, ice.Payload.Mid);
                }
            }

            await Task.Delay(250, ct);
        }

        Assert.True(answered, "Ответ на вызов не дошёл до вызывающего.");
        Assert.Equal(RTCPeerConnectionState.connected, peerA.State);
        Assert.Equal(RTCPeerConnectionState.connected, peerB.State);

        // Поток защищён DTLS-SRTP (§5.10).
        Assert.True(peerA.IsSecure);
        Assert.True(peerB.IsSecure);

        // Медиа: видео VP9 и звук Opus.
        var profile = new CallVideoProfile(320, 180, 15, 400);
        var source = new SyntheticScreenSource(320, 180);
        using var pipeline = new CallMediaPipeline(peerA, profile, record: true);

        var tone = new short[960 * 2];
        for (var i = 0; i < tone.Length; i++)
        {
            tone[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000) * 8000);
        }

        for (var frame = 0; frame < 10; frame++)
        {
            Assert.True(
                source.TryCapture(out var pixels)
                    && pipeline.PushVideoFrame(pixels, source.Width, source.Height),
                "Кадр не отправлен.");
            Assert.True(pipeline.PushAudioFrame(tone), "Звуковой пакет не отправлен.");
            await Task.Delay(60, ct);
        }

        await Task.Delay(1500, ct);

        Assert.NotEmpty(receivedVideo);
        Assert.NotEmpty(receivedAudio);
        Assert.True(pipeline.VideoFramesSent >= 10);
        Assert.True(pipeline.AudioPacketsSent >= 10);

        // Принятый кадр декодируется как VP9 (§5.7).
        using var decoder = new SIPSorcery.VP9.VP9Codec(400, 8, 30, 1);
        var decoded = decoder.DecodeVideo(receivedVideo.First(), SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.Bgra, SIPSorceryMedia.Abstractions.VideoCodecsEnum.VP9).ToList();
        Assert.NotEmpty(decoded);

        // Записанный поток — корректный WebM профиля VP9 + Opus (§5.7).
        var recorded = pipeline.GetRecordedFile();
        Assert.NotNull(recorded);
        var validation = MediaValidator.ValidateVideo(recorded!);
        Assert.True(validation.Accepted, validation.Error);
        Assert.Equal("vp9", validation.VideoCodec);
        Assert.Equal("opus", validation.AudioCodec);
    }

    private static List<CallIcePayload> Snapshot(List<CallIcePayload> source)
    {
        lock (source)
        {
            return [.. source];
        }
    }

    [Fact]
    public void Захват_экрана_доступен_на_Windows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Захват экрана проверяется на Windows.");
        }

        using var source = new WindowsScreenSource();
        if (!source.TryCapture(out var pixels))
        {
            Assert.Skip("В этом окружении нет доступного рабочего стола.");
        }

        Assert.True(source.Width > 0);
        Assert.True(source.Height > 0);
        Assert.Equal(source.Width * source.Height * 4, pixels.Length);
    }
}
