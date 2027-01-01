using Roy.Core.Camera;

namespace Roy.Core.Tests;

/// <summary>
/// Перевод кадра камеры в BGRA (§4.2): YUYV, NV12 и YUV420 — те форматы,
/// которые отдают модули захвата.
/// </summary>
public sealed class PixelConversionTests
{
    [Fact]
    public void YUYV_переводится_в_BGRA()
    {
        // Два пикселя: серый (Y=128, U=128, V=128) и белый (Y=255).
        var yuyv = new byte[]
        {
            128, 128, 255, 128,
        };

        var bgra = PixelConversion.YuyvToBgra(yuyv, 2, 1);

        Assert.Equal(8, bgra.Length);
        Assert.Equal(255, bgra[3]);
        Assert.Equal(255, bgra[7]);

        // Серый: каналы близки друг другу.
        Assert.True(Math.Abs(bgra[0] - bgra[1]) < 12, "Серый пиксель должен остаться серым.");
        Assert.True(Math.Abs(bgra[1] - bgra[2]) < 12, "Серый пиксель должен остаться серым.");
        Assert.True(bgra[0] > 90 && bgra[0] < 160, $"Неожиданная яркость серого: {bgra[0]}.");
    }

    [Fact]
    public void YUYV_красный_пиксель_даёт_красный()
    {
        // Y=81, U=90, V=240 — красный по BT.601.
        var yuyv = new byte[] { 81, 90, 81, 240 };

        var bgra = PixelConversion.YuyvToBgra(yuyv, 2, 1);

        Assert.True(bgra[2] > 200, $"Красного канала должно быть много: {bgra[2]}.");
        Assert.True(bgra[0] < 80, $"Синего канала должно быть мало: {bgra[0]}.");
    }

    [Fact]
    public void NV12_переводится_в_BGRA()
    {
        // 2×2: яркость 128 во всех пикселях, цветность 128/128 — серый.
        var nv12 = new byte[]
        {
            128, 128, 128, 128,
            128, 128, 128, 128,
            128, 128,
        };

        var bgra = PixelConversion.Nv12ToBgra(nv12, 2, 2);

        Assert.Equal(16, bgra.Length);
        for (var index = 0; index < 4; index++)
        {
            Assert.Equal(255, bgra[(index * 4) + 3]);
            Assert.True(Math.Abs(bgra[(index * 4)] - bgra[(index * 4) + 2]) < 12, "Пиксель должен остаться серым.");
        }
    }

    [Fact]
    public void YUV420_с_тремя_плоскостями_переводится_в_BGRA()
    {
        var y = new byte[] { 128, 128, 128, 128 };
        var u = new byte[] { 128, 128 };
        var v = new byte[] { 128, 128 };

        var bgra = PixelConversion.Yuv420ToBgra(y, u, v, 2, 2, 2, 1);

        Assert.Equal(16, bgra.Length);
        Assert.Equal(255, bgra[3]);
        Assert.True(Math.Abs(bgra[0] - bgra[2]) < 12, "Пиксель должен остаться серым.");
    }
}
