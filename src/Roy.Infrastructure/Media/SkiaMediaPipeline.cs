using System.Security.Cryptography;
using Roy.Application.Abstractions;
using Roy.Core.Limits;
using Roy.Core.Media;
using SkiaSharp;

namespace Roy.Infrastructure.Media;

/// <summary>
/// Конвейер конвертации фото (PoC этапа 0, §5.7–§5.8): исходный файл декодируется,
/// метаданные и цветовой профиль отбрасываются, изображение перекодируется в статичный WebP
/// (длинная сторона ≤ 2048 px, качество ~80) и готовится превью ≤ 64 КБ без EXIF/XMP/ICC.
/// </summary>
public sealed class SkiaMediaPipeline : IMediaPipeline
{
    public PhotoConversionResult? ConvertPhoto(byte[] source)
    {
        if (source is null || source.Length == 0)
        {
            return null;
        }

        SKBitmap? decoded;
        try
        {
            decoded = SKBitmap.Decode(source);
        }
        catch (Exception)
        {
            // Повреждённый или неподдерживаемый файл: конвертация не выполняется (§5.8).
            return null;
        }

        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
        {
            decoded?.Dispose();
            return null;
        }

        using (decoded)
        {
            // Очистка метаданных: новый битмап без цветового профиля и без данных EXIF.
            using var clean = new SKBitmap(
                decoded.Width,
                decoded.Height,
                SKColorType.Rgba8888,
                SKAlphaType.Premul);

            using (var canvas = new SKCanvas(clean))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.DrawBitmap(decoded, 0, 0);
            }

            var photo = EncodePhoto(clean);
            if (photo is null)
            {
                return null;
            }

            var preview = EncodePreview(clean);

            return new PhotoConversionResult(
                photo.Bytes,
                preview?.Bytes ?? [],
                photo.Width,
                photo.Height,
                Convert.ToHexString(SHA256.HashData(photo.Bytes)).ToLowerInvariant(),
                preview is null
                    ? string.Empty
                    : Convert.ToHexString(SHA256.HashData(preview.Bytes)).ToLowerInvariant());
        }
    }

    /// <summary>Полноразмерное фото: WebP, длинная сторона ≤ 2048, размер ≤ 5 МБ.</summary>
    private static EncodedImage? EncodePhoto(SKBitmap source)
    {
        var (width, height) = Scale(source.Width, source.Height, MediaLimits.MaxPhotoLongSide);
        var quality = MediaLimits.PhotoQuality;

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = Encode(source, width, height, quality);
            if (candidate is null)
            {
                return null;
            }

            if (candidate.Bytes.Length <= MediaLimits.MaxPhotoBytes)
            {
                return candidate;
            }

            // Файл не вписывается в лимит: уменьшаем качество, затем размер.
            quality = Math.Max(45, quality - 10);
            var (nextWidth, nextHeight) = Scale(width, height, (int)(Math.Max(width, height) * 0.85));
            width = nextWidth;
            height = nextHeight;
        }

        return null;
    }

    /// <summary>Превью: WebP ≤ 64 КБ (§4.4).</summary>
    private static EncodedImage? EncodePreview(SKBitmap source)
    {
        var (width, height) = Scale(source.Width, source.Height, MediaLimits.PreviewLongSide);
        var quality = MediaLimits.PreviewQuality;

        for (var attempt = 0; attempt < 12; attempt++)
        {
            var candidate = Encode(source, width, height, quality);
            if (candidate is null)
            {
                return null;
            }

            if (candidate.Bytes.Length <= ProtocolLimits.MaxPreviewBytesPerImage)
            {
                return candidate;
            }

            quality = Math.Max(30, quality - 8);
            var (nextWidth, nextHeight) = Scale(width, height, (int)(Math.Max(width, height) * 0.8));
            width = nextWidth;
            height = nextHeight;
        }

        return null;
    }

    private static EncodedImage? Encode(SKBitmap source, int width, int height, int quality)
    {
        using var resized = source.Resize(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul),
            new SKSamplingOptions(SKFilterMode.Linear));

        using var data = resized.Encode(SKEncodedImageFormat.Webp, quality);
        return data is null ? null : new EncodedImage(data.ToArray(), width, height);
    }

    /// <summary>Пропорциональное масштабирование под предел длинной стороны.</summary>
    private static (int Width, int Height) Scale(int width, int height, int maxLongSide)
    {
        var longSide = Math.Max(width, height);
        if (longSide <= maxLongSide || longSide == 0)
        {
            return (width, height);
        }

        var factor = (double)maxLongSide / longSide;
        return (
            Math.Max(1, (int)Math.Round(width * factor)),
            Math.Max(1, (int)Math.Round(height * factor)));
    }

    /// <summary>Закодированное изображение: байты и фактический размер.</summary>
    private sealed record EncodedImage(byte[] Bytes, int Width, int Height);
}
