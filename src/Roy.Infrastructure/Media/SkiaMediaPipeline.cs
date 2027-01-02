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
    /// <summary>Сколько раз конвертация повторяется при сбое нативной библиотеки.</summary>
    private const int TransientAttempts = 3;

    /// <summary>Пауза перед повтором, мс: растёт с каждой попыткой.</summary>
    private const int RetryDelayMilliseconds = 50;

    /// <summary>
    /// Причина последней неудачной конвертации: пусто, если последняя конвертация удалась.
    /// Отказ обязан объяснять себя — безымянный null нельзя ни разобрать, ни исправить.
    /// </summary>
    public string? LastError { get; private set; }

    /// <summary>Причина отказа текущей попытки.</summary>
    private string? _failure;

    /// <summary>Отказ текущей попытки повторяем: сбой нативной библиотеки, а не отказ файла.</summary>
    private bool _transient;

    public PhotoConversionResult? ConvertPhoto(byte[] source)
    {
        LastError = null;

        if (source is null || source.Length == 0)
        {
            LastError = "исходник пуст";
            return null;
        }

        // Декодер и кодировщик WebP живут в нативных библиотеках: на загруженной
        // машине или пока антивирус сканирует библиотеку, вызов может отказать.
        // Повтор дешевле потерянного фото, поэтому такой сбой лечится повтором.
        for (var attempt = 1; attempt <= TransientAttempts; attempt++)
        {
            var result = TryConvert(source);

            if (result is not null)
            {
                return result;
            }

            LastError = _failure;

            if (!_transient)
            {
                // Файл не декодируется: повтор не поможет — это отказ, а не сбой.
                return null;
            }

            Thread.Sleep(RetryDelayMilliseconds * attempt);
        }

        return null;
    }

    /// <summary>Одна попытка конвертации: результат либо причина отказа.</summary>
    private PhotoConversionResult? TryConvert(byte[] source)
    {
        _failure = null;
        _transient = false;

        SKBitmap? decoded;
        try
        {
            decoded = SKBitmap.Decode(source);
        }
        catch (Exception e)
        {
            // Повреждённый или неподдерживаемый файл: конвертация не выполняется (§5.8).
            // Сбой нативной библиотеки повторяем, отказ файла — нет.
            _failure = "декодирование не удалось: " + e.GetType().Name + ": " + e.Message;
            _transient = e is not System.Runtime.InteropServices.SEHException;
            return null;
        }

        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
        {
            _failure = "декодирование не удалось: файл не распознан";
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
    private EncodedImage? EncodePhoto(SKBitmap source)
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

        _failure = "фото не вписывается в лимит " + MediaLimits.MaxPhotoBytes + " байт";
        return null;
    }

    /// <summary>Превью: WebP ≤ 64 КБ (§4.4).</summary>
    private EncodedImage? EncodePreview(SKBitmap source)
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

        _failure = "превью не вписывается в лимит " + ProtocolLimits.MaxPreviewBytesPerImage + " байт";
        return null;
    }

    private EncodedImage? Encode(SKBitmap source, int width, int height, int quality)
    {
        using var resized = source.Resize(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul),
            new SKSamplingOptions(SKFilterMode.Linear));

        if (resized is null)
        {
            _failure = "масштабирование до " + width + "x" + height + " не удалось";
            _transient = true;
            return null;
        }

        SKData? data;
        try
        {
            data = resized.Encode(SKEncodedImageFormat.Webp, quality);
        }
        catch (Exception e)
        {
            _failure = "кодирование WebP " + width + "x" + height + " не удалось: "
                + e.GetType().Name + ": " + e.Message;
            _transient = true;
            return null;
        }

        if (data is null)
        {
            _failure = "кодирование WebP " + width + "x" + height + " (качество " + quality + ") не удалось";
            _transient = true;
            return null;
        }

        using (data)
        {
            return new EncodedImage(data.ToArray(), width, height);
        }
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
