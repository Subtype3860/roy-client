using System.Collections.Concurrent;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Roy.Core.Calls;
using Roy.Core.Media;
using Roy.Infrastructure.Calls;

namespace Roy.Core.Tests;

/// <summary>
/// PoC двустороннего звонка (этап 0, §4.2, §5.10): два соединения на звонок —
/// по одному на каждое направление медиа. Слот «a» несёт поток от первого
/// участника ко второму, слот «b» — обратно. Проверяется, что в обоих направлениях
/// идут видео VP9 и звук Opus под защитой DTLS-SRTP.
/// </summary>
public sealed class WebRtcBidirectionalPoCTests
{
    [Fact]
    public async Task Два_соединения_дают_видео_и_звук_в_обеих_сторонах()
    {
        var ct = TestContext.Current.CancellationToken;

        // Слот «a»: A отправляет, B принимает. Слот «b»: B отправляет, A принимает.
        using var aSender = new WebRtcPeer();
        using var aReceiver = new WebRtcPeer();
        using var bSender = new WebRtcPeer();
        using var bReceiver = new WebRtcPeer();

        aSender.AddMediaTracks(MediaStreamStatusEnum.SendOnly);
        bReceiver.AddMediaTracks(MediaStreamStatusEnum.RecvOnly);
        bSender.AddMediaTracks(MediaStreamStatusEnum.SendOnly);
        aReceiver.AddMediaTracks(MediaStreamStatusEnum.RecvOnly);

        // Кандидаты ICE разводятся по слотам: кандидат слота «a» идёт в соединение «a».
        aSender.IceCandidateReady += (candidate, mid) => bReceiver.AddIceCandidate(candidate, mid);
        bReceiver.IceCandidateReady += (candidate, mid) => aSender.AddIceCandidate(candidate, mid);
        bSender.IceCandidateReady += (candidate, mid) => aReceiver.AddIceCandidate(candidate, mid);
        aReceiver.IceCandidateReady += (candidate, mid) => bSender.AddIceCandidate(candidate, mid);

        var toB = new ConcurrentQueue<byte[]>();
        var toBAudio = new ConcurrentQueue<byte[]>();
        var toA = new ConcurrentQueue<byte[]>();
        var toAAudio = new ConcurrentQueue<byte[]>();
        bReceiver.VideoFrameReceived += frame => toB.Enqueue(frame);
        bReceiver.AudioFrameReceived += packet => toBAudio.Enqueue(packet);
        aReceiver.VideoFrameReceived += frame => toA.Enqueue(frame);
        aReceiver.AudioFrameReceived += packet => toAAudio.Enqueue(packet);

        // Слот «a»: предложение первого участника, ответ второго.
        var offerA = await aSender.CreateOfferAsync();
        var answerA = await bReceiver.CreateAnswerAsync(offerA);
        aSender.SetRemoteAnswer(answerA);

        // Слот «b»: предложение второго участника, ответ первого.
        var offerB = await bSender.CreateOfferAsync();
        var answerB = await aReceiver.CreateAnswerAsync(offerB);
        bSender.SetRemoteAnswer(answerB);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline
            && (aSender.State != RTCPeerConnectionState.connected
                || bReceiver.State != RTCPeerConnectionState.connected
                || bSender.State != RTCPeerConnectionState.connected
                || aReceiver.State != RTCPeerConnectionState.connected))
        {
            await Task.Delay(100, ct);
        }

        Assert.Equal(RTCPeerConnectionState.connected, aSender.State);
        Assert.Equal(RTCPeerConnectionState.connected, bReceiver.State);
        Assert.Equal(RTCPeerConnectionState.connected, bSender.State);
        Assert.Equal(RTCPeerConnectionState.connected, aReceiver.State);

        // Поток защищён DTLS-SRTP в обоих направлениях (§5.10).
        Assert.True(aSender.IsSecure);
        Assert.True(bReceiver.IsSecure);
        Assert.True(bSender.IsSecure);
        Assert.True(aReceiver.IsSecure);

        // Медиа: видео VP9 и звук Opus в каждом направлении.
        var profile = new CallVideoProfile(320, 180, 15, 400);
        var source = new SyntheticScreenSource(320, 180);
        using var pipelineA = new CallMediaPipeline(aSender, profile);
        using var pipelineB = new CallMediaPipeline(bSender, profile);

        var tone = new short[960 * 2];
        for (var i = 0; i < tone.Length; i++)
        {
            tone[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000) * 8000);
        }

        for (var frame = 0; frame < 10; frame++)
        {
            Assert.True(
                source.TryCapture(out var pixels)
                    && pipelineA.PushVideoFrame(pixels, source.Width, source.Height),
                "Кадр в слоте «a» не отправлен.");
            Assert.True(pipelineA.PushAudioFrame(tone), "Звук в слоте «a» не отправлен.");
            Assert.True(
                source.TryCapture(out var pixelsB)
                    && pipelineB.PushVideoFrame(pixelsB, source.Width, source.Height),
                "Кадр в слоте «b» не отправлен.");
            Assert.True(pipelineB.PushAudioFrame(tone), "Звук в слоте «b» не отправлен.");
            await Task.Delay(60, ct);
        }

        await Task.Delay(1500, ct);

        // Оба направления доставили видео и звук.
        Assert.NotEmpty(toB);
        Assert.NotEmpty(toBAudio);
        Assert.NotEmpty(toA);
        Assert.NotEmpty(toAAudio);
        Assert.True(pipelineA.VideoFramesSent >= 10);
        Assert.True(pipelineB.VideoFramesSent >= 10);
        Assert.True(pipelineA.AudioPacketsSent >= 10);
        Assert.True(pipelineB.AudioPacketsSent >= 10);

        // Принятый кадр в обоих направлениях декодируется как VP9 (§5.7).
        using var decoder = new SIPSorcery.VP9.VP9Codec(400, 8, 30, 1);
        var decodedB = decoder.DecodeVideo(
            toB.First(),
            VideoPixelFormatsEnum.Bgra,
            VideoCodecsEnum.VP9).ToList();
        Assert.NotEmpty(decodedB);

        var decodedA = decoder.DecodeVideo(
            toA.First(),
            VideoPixelFormatsEnum.Bgra,
            VideoCodecsEnum.VP9).ToList();
        Assert.NotEmpty(decodedA);
    }

    [Fact]
    public async Task Записи_обоих_направлений_собираются_в_два_контейнера_WebM()
    {
        var ct = TestContext.Current.CancellationToken;

        using var aSender = new WebRtcPeer();
        using var aReceiver = new WebRtcPeer();
        using var bSender = new WebRtcPeer();
        using var bReceiver = new WebRtcPeer();

        aSender.AddMediaTracks(MediaStreamStatusEnum.SendOnly);
        bReceiver.AddMediaTracks(MediaStreamStatusEnum.RecvOnly);
        bSender.AddMediaTracks(MediaStreamStatusEnum.SendOnly);
        aReceiver.AddMediaTracks(MediaStreamStatusEnum.RecvOnly);

        aSender.IceCandidateReady += (candidate, mid) => bReceiver.AddIceCandidate(candidate, mid);
        bReceiver.IceCandidateReady += (candidate, mid) => aSender.AddIceCandidate(candidate, mid);
        bSender.IceCandidateReady += (candidate, mid) => aReceiver.AddIceCandidate(candidate, mid);
        aReceiver.IceCandidateReady += (candidate, mid) => bSender.AddIceCandidate(candidate, mid);

        // Каждая сторона пишет принятый поток в свой контейнер (§5.8).
        var toB = new WebmWriter(320, 180, 15);
        var toA = new WebmWriter(320, 180, 15);
        bReceiver.VideoFrameReceived += frame => toB.WriteVideoFrame(frame, 0, isKeyFrame: true);
        bReceiver.AudioFrameReceived += packet => toB.WriteAudioPacket(packet, 0);
        aReceiver.VideoFrameReceived += frame => toA.WriteVideoFrame(frame, 0, isKeyFrame: true);
        aReceiver.AudioFrameReceived += packet => toA.WriteAudioPacket(packet, 0);

        var offerA = await aSender.CreateOfferAsync();
        var answerA = await bReceiver.CreateAnswerAsync(offerA);
        aSender.SetRemoteAnswer(answerA);

        var offerB = await bSender.CreateOfferAsync();
        var answerB = await aReceiver.CreateAnswerAsync(offerB);
        bSender.SetRemoteAnswer(answerB);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline
            && (aSender.State != RTCPeerConnectionState.connected
                || bReceiver.State != RTCPeerConnectionState.connected
                || bSender.State != RTCPeerConnectionState.connected
                || aReceiver.State != RTCPeerConnectionState.connected))
        {
            await Task.Delay(100, ct);
        }

        var profile = new CallVideoProfile(320, 180, 15, 400);
        var source = new SyntheticScreenSource(320, 180);
        using var pipelineA = new CallMediaPipeline(aSender, profile);
        using var pipelineB = new CallMediaPipeline(bSender, profile);

        var tone = new short[960 * 2];
        for (var i = 0; i < tone.Length; i++)
        {
            tone[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000) * 8000);
        }

        for (var frame = 0; frame < 5; frame++)
        {
            if (source.TryCapture(out var pixels))
            {
                pipelineA.PushVideoFrame(pixels, source.Width, source.Height);
            }

            pipelineA.PushAudioFrame(tone);

            if (source.TryCapture(out var pixelsB))
            {
                pipelineB.PushVideoFrame(pixelsB, source.Width, source.Height);
            }

            pipelineB.PushAudioFrame(tone);
            await Task.Delay(60, ct);
        }

        await Task.Delay(1500, ct);

        var fileB = toB.ToArray();
        var fileA = toA.ToArray();

        // Обе записи — корректный WebM профиля VP9 + Opus (§5.7, §5.8).
        var validationB = MediaValidator.ValidateVideo(fileB);
        Assert.True(validationB.Accepted, validationB.Error);
        Assert.Equal("vp9", validationB.VideoCodec);
        Assert.Equal("opus", validationB.AudioCodec);

        var validationA = MediaValidator.ValidateVideo(fileA);
        Assert.True(validationA.Accepted, validationA.Error);
        Assert.Equal("vp9", validationA.VideoCodec);
        Assert.Equal("opus", validationA.AudioCodec);
    }
}
