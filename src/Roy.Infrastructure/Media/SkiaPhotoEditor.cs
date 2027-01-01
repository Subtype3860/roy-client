using SkiaSharp;
using Roy.Application.Abstractions;
using Roy.Core.Media;

namespace Roy.Infrastructure.Media;

/// <summary>
/// Правка кадра фотографии (§5.8, ME-01…ME-05): кадрирование, поворот и масштаб.
/// Правка применяется к исходнику до конвертации в WebP, поэтому в ленту попадает
/// именно то изображение, которое собрал пользователь.
/// </summary>
public sealed class SkiaPhotoEditor : IPhotoEditor
{
    /// <summary>Предельная сторона результата: кадр не превращается в гигантскую картинку.</summary>
    private const int MaxSide = 4096;

    public byte[]? Apply(byte[] source, MediaEdit edit)
    {
        if (source.Length == 0)
        {
            return null;
        }

        var normalized = edit.Normalize();

        using var bitmap = SKBitmap.Decode(source);
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return null;
        }

        // Кадр обрезки в пикселях исходника.
        var cropLeft = (int)Math.Round(normalized.CropLeft * bitmap.Width);
        var cropTop = (int)Math.Round(normalized.CropTop * bitmap.Height);
        var cropRight = (int)Math.Round(normalized.CropRight * bitmap.Width);
        var cropBottom = (int)Math.Round(normalized.CropBottom * bitmap.Height);

        cropLeft = Math.Clamp(cropLeft, 0, bitmap.Width - 1);
        cropTop = Math.Clamp(cropTop, 0, bitmap.Height - 1);
        cropRight = Math.Clamp(cropRight, cropLeft + 1, bitmap.Width);
        cropBottom = Math.Clamp(cropBottom, cropTop + 1, bitmap.Height);

        var cropWidth = cropRight - cropLeft;
        var cropHeight = cropBottom - cropTop;

        var scale = normalized.Scale;
        var drawWidth = cropWidth * scale;
        var drawHeight = cropHeight * scale;

        // В повёрнутом кадре стороны меняются местами.
        var turned = normalized.Rotation is 90 or 270;
        var outputWidth = (int)Math.Round(turned ? drawHeight : drawWidth);
        var outputHeight = (int)Math.Round(turned ? drawWidth : drawHeight);

        outputWidth = Math.Clamp(outputWidth, 1, MaxSide);
        outputHeight = Math.Clamp(outputHeight, 1, MaxSide);

        using var target = new SKBitmap(outputWidth, outputHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(target);
        canvas.Clear(SKColors.Transparent);

        var sourceRect = new SKRect(cropLeft, cropTop, cropRight, cropBottom);
        var destination = new SKRect(
            (float)(-drawWidth / 2),
            (float)(-drawHeight / 2),
            (float)(drawWidth / 2),
            (float)(drawHeight / 2));

        canvas.Save();
        canvas.Translate(outputWidth / 2f, outputHeight / 2f);

        if (normalized.Rotation != 0)
        {
            canvas.RotateDegrees(normalized.Rotation);
        }

        canvas.DrawBitmap(bitmap, sourceRect, destination);
        canvas.Restore();

        using var image = SKImage.FromBitmap(target);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
