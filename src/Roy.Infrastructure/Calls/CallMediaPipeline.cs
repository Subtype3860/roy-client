using Roy.Core.Calls;
using Roy.Core.Media;
using SIPSorcery.VP9;
using SIPSorceryMedia.Abstractions;
using SkiaSharp;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Конвейер медиа звонка: кадр → масштаб до профиля → кодирование VP9 → отправка в RTP;
/// звук → кодирование Opus → отправка в RTP. При записи тот же поток собирается
/// в контейнер WebM (VP9 + Opus) — профиль публикации §5.7.
/// </summary>
public sealed class CallMediaPipeline : IDisposable
{
    private const int VideoClockRate = 90_000;

    private readonly WebRtcPeer _peer;
    private readonly CallVideoProfile _profile;
    private readonly VP9Codec _encoder;
    private readonly OpusAudioEncoder _opus;
    private readonly WebmWriter? _recorder;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private int _frameIndex;

    public CallMediaPipeline(
        WebRtcPeer peer,
        CallVideoProfile profile,
        bool record = false)
    {
        _peer = peer;
        _profile = profile;
        _encoder = new VP9Codec(profile.BitrateKbps, 8, Math.Max(1, profile.FrameRate * 2), 1);
        _opus = new OpusAudioEncoder();

        if (record)
        {
            _recorder = new WebmWriter(profile.Width, profile.Height, profile.FrameRate);
        }
    }

    /// <summary>Число отправленных видеокадров.</summary>
    public int VideoFramesSent { get; private set; }

    /// <summary>Число отправленных звуковых пакетов.</summary>
    public int AudioPacketsSent { get; private set; }

    /// <summary>Кодирует и отправляет кадр; пиксели — BGRA, сверху вниз.</summary>
    public bool PushVideoFrame(byte[] pixels, int width, int height)
    {
        if (pixels.Length == 0 || width <= 0 || height <= 0)
        {
            return false;
        }

        var scaled = Resize(pixels, width, height, _profile.Width, _profile.Height);
        var encoded = _encoder.EncodeVideo(
            _profile.Width,
            _profile.Height,
            scaled,
            VideoPixelFormatsEnum.Bgra,
            VideoCodecsEnum.VP9);

        if (encoded is null || encoded.Length == 0)
        {
            return false;
        }

        var timestampMs = (int)(DateTimeOffset.UtcNow - _startedAt).TotalMilliseconds;
        var isKeyFrame = _frameIndex % Math.Max(1, _profile.FrameRate * 2) == 0;

        if (!_peer.SendVideoFrame(encoded, (uint)(VideoClockRate / _profile.FrameRate)))
        {
            return false;
        }

        _recorder?.WriteVideoFrame(encoded, timestampMs, isKeyFrame);
        _frameIndex++;
        VideoFramesSent++;
        return true;
    }

    /// <summary>Кодирует и отправляет звуковой пакет.</summary>
    public bool PushAudioFrame(short[] pcm)
    {
        var encoded = _opus.EncodeAudio(pcm, _opus.SupportedFormats[0]);
        if (encoded is null || encoded.Length == 0)
        {
            return false;
        }

        var timestampMs = (int)(DateTimeOffset.UtcNow - _startedAt).TotalMilliseconds;
        if (!_peer.SendAudioFrame(encoded, (uint)(pcm.Length / 2)))
        {
            return false;
        }

        _recorder?.WriteAudioPacket(encoded, timestampMs);
        AudioPacketsSent++;
        return true;
    }

    /// <summary>Готовый файл записи (WebM, VP9 + Opus); без записи — null.</summary>
    public byte[]? GetRecordedFile() => _recorder?.ToArray();

    /// <summary>Масштабирует кадр до профиля звонка (§5.10: старт 480p, максимум 720p).</summary>
    private static byte[] Resize(byte[] pixels, int width, int height, int targetWidth, int targetHeight)
    {
        if (width == targetWidth && height == targetHeight)
        {
            return pixels;
        }

        using var source = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, source.GetPixels(), pixels.Length);

        using var resized = source.Resize(
            new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul),
            new SKSamplingOptions(SKFilterMode.Linear));

        return resized.Bytes;
    }

    public void Dispose() => _encoder.Dispose();
}
