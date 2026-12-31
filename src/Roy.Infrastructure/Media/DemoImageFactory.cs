using SkiaSharp;

namespace Roy.Infrastructure.Media;

/// <summary>
/// Демонстрационный источник изображения для проверки конвейера (PoC этапа 0).
/// Системный picker подключается вместе с платформенными головами (§5.8, шаг 1).
/// </summary>
public static class DemoImageFactory
{
    /// <summary>Создаёт детерминированный PNG заданного размера.</summary>
    public static byte[] CreateSamplePng(int width = 1600, int height = 1200)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);

        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(24, 42, 36));

            using var sky = new SKPaint { Color = new SKColor(38, 92, 70) };
            canvas.DrawRect(0, 0, width, height * 0.6f, sky);

            using var sun = new SKPaint { Color = new SKColor(226, 214, 120), IsAntialias = true };
            canvas.DrawCircle(width * 0.72f, height * 0.26f, height * 0.13f, sun);

            using var field = new SKPaint { Color = new SKColor(58, 110, 64) };
            canvas.DrawRect(0, height * 0.6f, width, height * 0.4f, field);

            using var furrow = new SKPaint { Color = new SKColor(46, 92, 52) };
            for (var i = 0; i < 14; i++)
            {
                var offset = i * width / 14f;
                canvas.DrawRect(offset, height * 0.6f, width / 40f, height * 0.4f, furrow);
            }
        }

        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }
}
