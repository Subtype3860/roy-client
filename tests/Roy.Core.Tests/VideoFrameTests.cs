using SIPSorcery.VP9;
using SIPSorceryMedia.Abstractions;
using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Формат кадра, принятого по WebRTC: декодер VP9 отдаёт три байта на пиксель (BGR),
/// поэтому для отображения кадр приводится к BGRA (§5.10).
/// </summary>
public sealed class VideoFrameTests
{
    [Fact]
    public void Буфер_BGR_превращается_в_BGRA_с_непрозрачной_альфой()
    {
        var source = new byte[] { 10, 20, 30, 40, 50, 60 };
        var result = PixelFormats.BgrToBgra(source, 2, 1);

        Assert.Equal(8, result.Length);
        Assert.Equal(10, result[0]);
        Assert.Equal(20, result[1]);
        Assert.Equal(30, result[2]);
        Assert.Equal(255, result[3]);
        Assert.Equal(40, result[4]);
        Assert.Equal(50, result[5]);
        Assert.Equal(60, result[6]);
        Assert.Equal(255, result[7]);
    }

    [Fact]
    public void Декодер_VP9_отдаёт_три_байта_на_пиксель()
    {
        const int width = 64;
        const int height = 64;

        // Исходник в BGRA: красный цвет.
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 2] = 255;
            pixels[i + 3] = 255;
        }

        using var codec = new VP9Codec(800, 8, 30, 1);
        var encoded = codec.EncodeVideo(width, height, pixels, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP9);
        Assert.NotNull(encoded);

        var decoder = new VP9Codec(800, 8, 30, 1);
        var sample = decoder.DecodeVideo(encoded!, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP9).First();

        // Декодер отдаёт BGR: три байта на пиксель, каналы B, G, R.
        Assert.Equal(width * height * 3, sample.Sample.Length);
        Assert.Equal(3, PixelFormats.BytesPerPixel(sample.Sample.Length, width, height));

        var display = PixelFormats.BgrToBgra(sample.Sample, width, height);
        Assert.Equal(width * height * 4, display.Length);

        // Красный канал сохранился: в BGRA это третий байт пикселя.
        Assert.True(display[2] > 200, $"Красный канал потерян: {display[2]}");
        Assert.Equal(255, display[3]);
    }
}
