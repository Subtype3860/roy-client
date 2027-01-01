using SIPSorcery.VP9;
using SIPSorceryMedia.Abstractions;
using Roy.Application.Abstractions;

namespace Roy.Infrastructure.Media;

/// <summary>
/// Встроенный декодер VP9 (PL-01): чистый .NET-порт libvpx из пакета SIPSorcery.VP9.
/// Системный плеер, браузер и WebView не используются, нативных библиотек нет.
///
/// Кодек внутри класса содержит и кодировщик, и декодировщик; параметры конструктора
/// относятся к кодированию, а размер кадра декодировщик берёт из самого потока.
/// </summary>
public sealed class Vp9VideoDecoder : IVideoFrameDecoder
{
    private const int TargetBitrateKbps = 500;
    private const int Speed = 8;
    private const int KeyFrameInterval = 30;
    private const int Threads = 1;

    private readonly object _gate = new();

    private VP9Codec? _codec;

    /// <summary>Публикации публикуются только в VP9 (§5.7).</summary>
    public bool Supports(string codec)
        => codec.Equals("vp9", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<DecodedVideoFrame> Decode(byte[] frame, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(frame);

        lock (_gate)
        {
            _codec ??= new VP9Codec(TargetBitrateKbps, Speed, KeyFrameInterval, Threads);

            var images = _codec.DecodeVideoFaster(frame, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP9);
            var frames = new List<DecodedVideoFrame>(images.Count());

            foreach (var image in images)
            {
                frames.Add(new DecodedVideoFrame(image.Width, image.Height, ToBgra(image)));
            }

            return frames;
        }
    }

    /// <summary>
    /// Декодер отдаёт упакованный BGR (три байта на пиксель). Контракт кадра —
    /// BGRA (четыре байта), поэтому цвет переносится, а альфа всегда 255:
    /// видеокадр непрозрачный.
    /// </summary>
    private static byte[] ToBgra(RawImage image)
    {
        var source = image.GetBuffer();
        var bytesPerPixel = image.PixelFormat is VideoPixelFormatsEnum.Bgra or VideoPixelFormatsEnum.Rgba ? 4 : 3;
        var stride = image.Stride > 0 ? image.Stride : image.Width * bytesPerPixel;
        var bgra = new byte[image.Width * image.Height * 4];

        for (var row = 0; row < image.Height; row++)
        {
            var rowStart = row * stride;

            for (var column = 0; column < image.Width; column++)
            {
                var sourceIndex = rowStart + column * bytesPerPixel;
                if (sourceIndex + bytesPerPixel > source.Length)
                {
                    // Кадр обрезан: остальные пиксели остаются чёрными.
                    continue;
                }

                var target = (row * image.Width + column) * 4;
                var first = source[sourceIndex];
                var second = source[sourceIndex + 1];
                var third = source[sourceIndex + 2];

                if (image.PixelFormat is VideoPixelFormatsEnum.Rgb or VideoPixelFormatsEnum.Rgba)
                {
                    // Порядок R,G,B приводится к B,G,R.
                    bgra[target] = third;
                    bgra[target + 1] = second;
                    bgra[target + 2] = first;
                }
                else
                {
                    bgra[target] = first;
                    bgra[target + 1] = second;
                    bgra[target + 2] = third;
                }

                bgra[target + 3] = 255;
            }
        }

        return bgra;
    }
}
