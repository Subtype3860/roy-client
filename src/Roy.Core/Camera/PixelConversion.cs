namespace Roy.Core.Camera;

/// <summary>
/// Перевод кадра камеры в BGRA (§4.2): модули захвата отдают кадр в YUV,
/// а WebRTC и встроенный плеер работают с BGRA. Преобразование одинаково
/// для всех платформ, поэтому проверяется обычными тестами.
/// </summary>
public static class PixelConversion
{
    /// <summary>YUYV (YUY2) → BGRA: на два пикселя четыре байта.</summary>
    /// <param name="source">Кадр в формате YUYV.</param>
    /// <param name="width">Ширина кадра.</param>
    /// <param name="height">Высота кадра.</param>
    public static byte[] YuyvToBgra(ReadOnlySpan<byte> source, int width, int height)
    {
        var result = new byte[Math.Max(0, width * height * 4)];
        if (width <= 0 || height <= 0)
        {
            return result;
        }

        for (var y = 0; y < height; y++)
        {
            var rowStart = y * width * 2;

            for (var x = 0; x < width; x += 2)
            {
                var offset = rowStart + (x * 2);
                if (offset + 3 >= source.Length)
                {
                    break;
                }

                var u = source[offset + 1];
                var v = source[offset + 3];

                WriteBgra(result, (y * width) + x, source[offset], u, v);

                if (x + 1 < width && offset + 2 < source.Length)
                {
                    WriteBgra(result, (y * width) + x + 1, source[offset + 2], u, v);
                }
            }
        }

        return result;
    }

    /// <summary>NV12 → BGRA: плоскость яркости и чередующиеся пары цветности.</summary>
    /// <param name="source">Кадр в формате NV12.</param>
    /// <param name="width">Ширина кадра.</param>
    /// <param name="height">Высота кадра.</param>
    public static byte[] Nv12ToBgra(ReadOnlySpan<byte> source, int width, int height)
    {
        var result = new byte[Math.Max(0, width * height * 4)];
        if (width <= 0 || height <= 0)
        {
            return result;
        }

        var lumaSize = width * height;

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var luma = y * width + x;
                if (luma >= lumaSize || luma >= source.Length)
                {
                    break;
                }

                var chroma = lumaSize + ((y / 2) * width) + x;
                var pair = chroma - (x % 2);

                var u = pair >= 0 && pair < source.Length ? source[pair] : (byte)128;
                var v = pair + 1 >= 0 && pair + 1 < source.Length ? source[pair + 1] : (byte)128;

                WriteBgra(result, luma, source[luma], u, v);
            }
        }

        return result;
    }

    /// <summary>
    /// YUV420 с тремя плоскостями (Y, U, V) → BGRA: так отдаёт кадр
    /// модуль захвата на Android.
    /// </summary>
    /// <param name="y">Плоскость яркости.</param>
    /// <param name="u">Плоскость цветности U.</param>
    /// <param name="v">Плоскость цветности V.</param>
    /// <param name="width">Ширина кадра.</param>
    /// <param name="height">Высота кадра.</param>
    /// <param name="yStride">Шаг строки плоскости яркости.</param>
    /// <param name="uvStride">Шаг строки плоскостей цветности.</param>
    public static byte[] Yuv420ToBgra(
        ReadOnlySpan<byte> y,
        ReadOnlySpan<byte> u,
        ReadOnlySpan<byte> v,
        int width,
        int height,
        int yStride,
        int uvStride)
    {
        var result = new byte[Math.Max(0, width * height * 4)];
        if (width <= 0 || height <= 0)
        {
            return result;
        }

        var lumaStride = yStride > 0 ? yStride : width;
        var chromaStride = uvStride > 0 ? uvStride : width / 2;

        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var lumaIndex = row * lumaStride + column;
                if (lumaIndex >= y.Length)
                {
                    break;
                }

                var chromaRow = row / 2;
                var chromaColumn = column / 2;

                var uIndex = chromaRow * chromaStride + chromaColumn;
                var vIndex = chromaRow * chromaStride + chromaColumn;

                var uValue = uIndex < u.Length ? u[uIndex] : (byte)128;
                var vValue = vIndex < v.Length ? v[vIndex] : (byte)128;

                WriteBgra(result, (row * width) + column, y[lumaIndex], uValue, vValue);
            }
        }

        return result;
    }

    /// <summary>Запись одного пикселя в BGRA по формулам BT.601.</summary>
    private static void WriteBgra(Span<byte> target, int index, byte luma, byte u, byte v)
    {
        var c = luma - 16;
        var d = u - 128;
        var e = v - 128;

        var r = (298 * c + 409 * e + 128) >> 8;
        var g = (298 * c - 100 * d - 208 * e + 128) >> 8;
        var b = (298 * c + 516 * d + 128) >> 8;

        var offset = index * 4;
        if (offset + 3 >= target.Length)
        {
            return;
        }

        target[offset] = (byte)Math.Clamp(b, 0, 255);
        target[offset + 1] = (byte)Math.Clamp(g, 0, 255);
        target[offset + 2] = (byte)Math.Clamp(r, 0, 255);
        target[offset + 3] = 255;
    }
}
