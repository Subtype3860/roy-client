namespace Roy.Core.Media;

/// <summary>
/// Правка кадра видео (§5.8, ME-01…ME-05): область кадрирования и поворот.
/// Кадр — плотный BGRA, тот же формат, что даёт декодер VP9. Поворот идёт
/// по часовой стрелке, как в редакторе фотографии, поэтому одна и та же
/// правка выглядит одинаково в ленте и в редакторе.
/// </summary>
public static class FrameTransform
{
    /// <summary>
    /// Размер кадра после правки: кадрирование отсекает края,
    /// а поворот на 90° меняет стороны местами.
    /// </summary>
    public static (int Width, int Height) Measure(int width, int height, MediaEdit edit)
    {
        var normalized = edit.Normalize();
        var (left, top, right, bottom) = CropBounds(width, height, normalized);

        var croppedWidth = right - left;
        var croppedHeight = bottom - top;

        return normalized.Rotation is 90 or 270
            ? (croppedHeight, croppedWidth)
            : (croppedWidth, croppedHeight);
    }

    /// <summary>
    /// Применяет правку к кадру: сначала отсекается область кадрирования,
    /// затем кадр поворачивается. Возвращает новый кадр и его размеры.
    /// </summary>
    public static (byte[] Bgra, int Width, int Height) Apply(byte[] bgra, int width, int height, MediaEdit edit)
    {
        var normalized = edit.Normalize();

        if (bgra.Length < width * height * 4 || width <= 0 || height <= 0)
        {
            return (bgra, width, height);
        }

        var (left, top, right, bottom) = CropBounds(width, height, normalized);
        var croppedWidth = right - left;
        var croppedHeight = bottom - top;

        var cropped = new byte[croppedWidth * croppedHeight * 4];
        for (var y = 0; y < croppedHeight; y++)
        {
            var sourceRow = (top + y) * width;
            var targetRow = y * croppedWidth;
            for (var x = 0; x < croppedWidth; x++)
            {
                var source = (sourceRow + left + x) * 4;
                var target = (targetRow + x) * 4;
                cropped[target] = bgra[source];
                cropped[target + 1] = bgra[source + 1];
                cropped[target + 2] = bgra[source + 2];
                cropped[target + 3] = bgra[source + 3];
            }
        }

        return Rotate(cropped, croppedWidth, croppedHeight, normalized.Rotation);
    }

    /// <summary>Границы кадрирования в пикселях исходника: кадр не выходит за исходник.</summary>
    private static (int Left, int Top, int Right, int Bottom) CropBounds(int width, int height, MediaEdit edit)
    {
        var left = (int)Math.Round(edit.CropLeft * width);
        var top = (int)Math.Round(edit.CropTop * height);
        var right = (int)Math.Round(edit.CropRight * width);
        var bottom = (int)Math.Round(edit.CropBottom * height);

        left = Math.Clamp(left, 0, width - 1);
        top = Math.Clamp(top, 0, height - 1);
        right = Math.Clamp(right, left + 1, width);
        bottom = Math.Clamp(bottom, top + 1, height);

        return (left, top, right, bottom);
    }

    /// <summary>Поворот кадра по часовой стрелке на 90°, 180° или 270°.</summary>
    private static (byte[] Bgra, int Width, int Height) Rotate(byte[] bgra, int width, int height, int rotation)
    {
        if (rotation == 0)
        {
            return (bgra, width, height);
        }

        var turned = rotation is 90 or 270;
        var targetWidth = turned ? height : width;
        var targetHeight = turned ? width : height;
        var result = new byte[targetWidth * targetHeight * 4];

        for (var y = 0; y < targetHeight; y++)
        {
            for (var x = 0; x < targetWidth; x++)
            {
                int sourceX;
                int sourceY;

                switch (rotation)
                {
                    case 90:
                        sourceX = y;
                        sourceY = height - 1 - x;
                        break;
                    case 180:
                        sourceX = width - 1 - x;
                        sourceY = height - 1 - y;
                        break;
                    default:
                        sourceX = width - 1 - y;
                        sourceY = x;
                        break;
                }

                var source = (sourceY * width + sourceX) * 4;
                var target = (y * targetWidth + x) * 4;
                result[target] = bgra[source];
                result[target + 1] = bgra[source + 1];
                result[target + 2] = bgra[source + 2];
                result[target + 3] = bgra[source + 3];
            }
        }

        return (result, targetWidth, targetHeight);
    }
}
