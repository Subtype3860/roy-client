using Roy.Core.Media;

namespace Roy.Core.Calls;

/// <summary>
/// Профиль кодеков звонка 1:1 (§5.10): видео — VP9 (обязательный), звук — Opus.
/// AV1 допускается только после подтверждения поддержки на всех P0-ОС и пока выключен.
/// Разрешение: старт 480p, максимум 720p при 30 fps.
/// </summary>
public static class CallCodecPolicy
{
    public const string VideoVp9 = "VP9";

    public const string VideoAv1 = "AV1";

    public const string AudioOpus = "OPUS";

    /// <summary>
    /// AV1 выключен до подтверждения матрицы «кодек × платформа» (§5.7, §5.10, AC-23).
    /// Источник истины — матрица кодеков: она же решает судьбу публикации AV1.
    /// </summary>
    public static bool Av1Enabled => CodecMatrix.IsPublishable(MediaCodecs.VideoAv1);

    public const int StartWidth = 854;

    public const int StartHeight = 480;

    public const int MaxWidth = 1280;

    public const int MaxHeight = 720;

    public const int MaxFrameRate = 30;

    public const int StartBitrateKbps = 800;

    public const int MaxBitrateKbps = 2500;

    public const int AudioSampleRate = 48000;

    public const int AudioChannels = 2;

    /// <summary>Разрешён ли видеокодек профиля.</summary>
    public static bool IsAllowedVideoCodec(string? codec)
    {
        var value = Normalize(codec);
        return value == VideoVp9 || (Av1Enabled && value == VideoAv1);
    }

    /// <summary>Разрешён ли аудиокодек профиля.</summary>
    public static bool IsAllowedAudioCodec(string? codec) => Normalize(codec) == AudioOpus;

    /// <summary>Приводит имя кода к виду SDP: без кавычек, в верхнем регистре.</summary>
    public static string Normalize(string? codec)
        => (codec ?? string.Empty).Trim().Trim('"').ToUpperInvariant();

    /// <summary>
    /// Профиль видео для источника: старт 480p, при большем разрешении — не выше 720p при 30 fps (§5.10).
    /// </summary>
    public static CallVideoProfile ProfileFor(int width, int height, int frameRate)
    {
        var fps = Math.Clamp(frameRate <= 0 ? MaxFrameRate : frameRate, 1, MaxFrameRate);
        var targetWidth = width <= StartWidth ? width : MaxWidth;
        var targetHeight = height <= StartHeight ? height : MaxHeight;

        // Соотношение сторон сохраняется, разрешение округляется вниз до чётного.
        if (width > 0 && height > 0 && width > StartWidth)
        {
            var scale = (double)MaxWidth / width;
            targetHeight = (int)(height * scale);
        }

        // Ширина кратна четырём: кодек VP9 выравнивает шаг кадра по четырём пикселям,
        // иначе принятый кадр приходит обрезанным по высоте.
        targetWidth -= targetWidth % 4;
        targetHeight -= targetHeight % 2;

        if (targetWidth <= 0 || targetHeight <= 0)
        {
            targetWidth = StartWidth - (StartWidth % 4);
            targetHeight = StartHeight;
        }

        var bitrate = targetWidth >= MaxWidth ? MaxBitrateKbps : StartBitrateKbps;
        return new CallVideoProfile(targetWidth, targetHeight, fps, bitrate);
    }
}

/// <summary>Параметры видеопотока звонка.</summary>
public sealed record CallVideoProfile(int Width, int Height, int FrameRate, int BitrateKbps);
