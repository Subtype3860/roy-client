using System.Security.Cryptography;
using System.Text;
using Roy.Application.Abstractions;
using Roy.Core.Media;
using Roy.Infrastructure.Media;
using SkiaSharp;

namespace Roy.Core.Tests;

/// <summary>
/// Конвейер конвертации фото (PoC этапа 0, §5.7–§5.8): фото → статичный WebP без метаданных,
/// длинная сторона ≤ 2048, размер ≤ 5 МБ, превью ≤ 64 КБ.
/// </summary>
public sealed class MediaPipelineTests
{
    [Fact]
    public void Фото_конвертируется_в_статичный_WebP_без_метаданных()
    {
        var source = CreateBitmap(3200, 2400, withColorProfile: true);
        var pipeline = new SkiaMediaPipeline();

        var result = Конвертировать(pipeline, source);

        Assert.Equal("RIFF", Encoding.ASCII.GetString(result.Photo, 0, 4));
        Assert.Equal("WEBP", Encoding.ASCII.GetString(result.Photo, 8, 4));

        // Длинная сторона уменьшается до 2048 px (§5.7).
        Assert.Equal(2048, result.Width);
        Assert.Equal(1536, result.Height);

        // Структурная проверка результата: WebP принимается, метаданных нет (§5.8).
        var validation = MediaValidator.ValidatePhoto(result.Photo);
        Assert.True(validation.Accepted, validation.Error);
        Assert.Empty(validation.NotesList);

        Assert.True(result.Photo.Length <= MediaLimits.MaxPhotoBytes);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(result.Photo)).ToLowerInvariant(),
            result.Sha256);
    }

    [Fact]
    public void Превью_не_превышает_64_КБ_и_тоже_без_метаданных()
    {
        // Шумное изображение — худший случай для размера превью.
        var source = CreateNoisyBitmap(2400, 1800);
        var pipeline = new SkiaMediaPipeline();

        var result = Конвертировать(pipeline, source);

        Assert.NotEmpty(result.Preview);
        Assert.True(
            result.Preview.Length <= ProtocolLimitsPreviewLimit,
            $"Превью {result.Preview.Length} байт больше лимита 64 КБ.");

        var validation = MediaValidator.ValidatePhoto(result.Preview);
        Assert.True(validation.Accepted, validation.Error);
        Assert.Empty(validation.NotesList);
    }

    [Fact]
    public void Цветовой_профиль_исходника_не_попадает_в_WebP()
    {
        // PNG с ICC-профилем: в WebP чанка ICCP быть не должно (§4.4).
        using var bitmap = new SKBitmap(
            64,
            64,
            SKColorType.Rgba8888,
            SKAlphaType.Premul,
            SKColorSpace.CreateSrgb());
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(200, 40, 60));
        }

        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var pngBytes = png.ToArray();

        // Исходник несёт цветовой профиль: он не должен попасть в публикуемый WebP.
        using var decoded = SKBitmap.Decode(pngBytes);
        Assert.NotNull(decoded?.ColorSpace);

        var pipeline = new SkiaMediaPipeline();
        var result = Конвертировать(pipeline, pngBytes);

        Assert.DoesNotContain("ICCP", Encoding.ASCII.GetString(result.Photo), StringComparison.Ordinal);
        Assert.Empty(MediaValidator.ValidatePhoto(result.Photo).NotesList);
    }

    [Fact]
    public void Нечитаемый_файл_не_конвертируется()
    {
        var pipeline = new SkiaMediaPipeline();

        Assert.Null(pipeline.ConvertPhoto(new byte[] { 1, 2, 3, 4, 5 }));
        Assert.Null(pipeline.ConvertPhoto([]));
    }

    [Fact]
    public void Анимированный_WebP_отклоняется_валидатором()
    {
        // Контейнер RIFF/WEBP с чанком ANIM: анимация запрещена (§5.7).
        var animated = BuildAnimatedWebP();

        var result = MediaValidator.ValidatePhoto(animated);

        Assert.False(result.Accepted);
        Assert.Contains("Анимированный", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Файл_не_WebP_отклоняется_валидатором()
    {
        var result = MediaValidator.ValidatePhoto(new byte[] { 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9 });

        Assert.False(result.Accepted);
        Assert.Contains("WebP", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Слишком_большое_фото_отклоняется_по_лимиту()
    {
        var huge = new byte[MediaLimits.MaxPhotoBytes + 1];

        var result = MediaValidator.ValidatePhoto(huge);

        Assert.False(result.Accepted);
        Assert.Contains("МБ", result.Error!, StringComparison.Ordinal);
    }

    private const int ProtocolLimitsPreviewLimit = 64 * 1024;

    /// <summary>
    /// Конвертация с внятной причиной отказа: безымянный null не разобрать,
    /// а отказ приходит из-под тяжёлой нагрузки и обязан объяснять себя.
    /// </summary>
    private static PhotoConversionResult Конвертировать(SkiaMediaPipeline pipeline, byte[] source)
    {
        var result = pipeline.ConvertPhoto(source);

        Assert.True(result is not null, $"Конвертация не удалась: {pipeline.LastError}");

        return result!;
    }

    private static byte[] CreateBitmap(int width, int height, bool withColorProfile)
    {
        using var bitmap = new SKBitmap(
            width,
            height,
            SKColorType.Rgba8888,
            SKAlphaType.Premul,
            withColorProfile ? SKColorSpace.CreateSrgb() : null);

        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(28, 90, 60));
            using var paint = new SKPaint { Color = new SKColor(230, 240, 120), IsAntialias = true };
            canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) / 6f, paint);
        }

        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }

    /// <summary>Шумное изображение: худший случай для размера превью.</summary>
    private static byte[] CreateNoisyBitmap(int width, int height)
    {
        var random = new Random(20261230);

        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Black);

            for (var i = 0; i < 4000; i++)
            {
                using var paint = new SKPaint
                {
                    Color = new SKColor(
                        (byte)random.Next(256),
                        (byte)random.Next(256),
                        (byte)random.Next(256)),
                };

                canvas.DrawRect(
                    random.Next(width),
                    random.Next(height),
                    random.Next(12) + 1,
                    random.Next(12) + 1,
                    paint);
            }
        }

        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }

    /// <summary>Минимальный анимированный WebP: RIFF/WEBP с чанком ANIM.</summary>
    private static byte[] BuildAnimatedWebP()
    {
        var anim = new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        var chunks = new List<byte>();
        chunks.AddRange(Encoding.ASCII.GetBytes("ANIM"));
        chunks.AddRange(BitConverter.GetBytes((uint)anim.Length));
        chunks.AddRange(anim);

        var payload = new List<byte>();
        payload.AddRange(Encoding.ASCII.GetBytes("WEBP"));
        payload.AddRange(chunks);

        var result = new List<byte>();
        result.AddRange(Encoding.ASCII.GetBytes("RIFF"));
        result.AddRange(BitConverter.GetBytes((uint)payload.Count));
        result.AddRange(payload);
        return result.ToArray();
    }
}
