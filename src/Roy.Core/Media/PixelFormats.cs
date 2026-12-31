namespace Roy.Core.Media;

/// <summary>
/// Преобразования пиксельных буферов звонка.
/// Декодер VP9 (SIPSorcery.VP9) отдаёт кадр в формате BGR — три байта на пиксель,
/// хотя запрошен BGRA. Для отображения кадр приводится к BGRA (§5.10).
/// </summary>
public static class PixelFormats
{
    /// <summary>Приводит буфер BGR к буферу BGRA: добавляется непрозрачная альфа.</summary>
    public static byte[] BgrToBgra(byte[] source, int width, int height)
    {
        if (source.Length == 0 || width <= 0 || height <= 0)
        {
            return [];
        }

        var result = new byte[width * height * 4];
        var pixels = Math.Min(width * height, source.Length / 3);

        for (var i = 0; i < pixels; i++)
        {
            var from = i * 3;
            var to = i * 4;

            result[to] = source[from];
            result[to + 1] = source[from + 1];
            result[to + 2] = source[from + 2];
            result[to + 3] = 0xFF;
        }

        return result;
    }

    /// <summary>Число байт на пиксель в буфере: 3 для BGR, 4 для BGRA.</summary>
    public static int BytesPerPixel(int bufferLength, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        var pixels = width * height;
        return pixels == 0 ? 0 : bufferLength / pixels;
    }
}
