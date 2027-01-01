using SIPSorcery.VP9;
using SIPSorceryMedia.Abstractions;
using Roy.Core.Media;

namespace Roy.Infrastructure.Media;

/// <summary>
/// Демонстрационный ролик для встроенного плеера (--screen=player, §9.2):
/// несколько кадров VP9 в контейнере WebM. Файл собирается на устройстве,
/// внешние ресурсы не нужны.
/// </summary>
public static class DemoVideoFactory
{
    /// <summary>
    /// Собирает ролик: меняющийся кадр, каждые 30 кадров — опорный.
    /// Шаг меток времени задаётся отдельно: так готовится длинный ролик
    /// для проверки обрезки (MD-17).
    /// </summary>
    public static byte[] CreateSampleWebm(
        int width = 640,
        int height = 360,
        int frames = 30,
        int frameRate = 30,
        int stepMs = 0)
    {
        var codec = new VP9Codec(800, 8, 30, 1);

        // Частота задаётся явно: иначе кодировщик сверяет кадры по времени
        // прихода и выдаёт разный результат от запуска к запуску.
        codec.FrameRate = frameRate;

        var writer = new WebmWriter(width, height, frameRate);

        for (var index = 0; index < frames; index++)
        {
            var raw = new byte[width * height * 4];
            var shift = (byte)(index * 3);

            for (var pixel = 0; pixel < raw.Length; pixel += 4)
            {
                raw[pixel] = (byte)(40 + shift);
                raw[pixel + 1] = (byte)(90 - shift / 2);
                raw[pixel + 2] = (byte)(200 - shift);
                raw[pixel + 3] = 255;
            }

            var encoded = codec.EncodeVideo(width, height, raw, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP9);
            var timestamp = stepMs > 0 ? index * stepMs : index * 1000 / frameRate;
            writer.WriteVideoFrame(encoded, timestamp, isKeyFrame: index % 30 == 0);
        }

        return writer.ToArray();
    }
}
