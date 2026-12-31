namespace Roy.Core.Media;

/// <summary>Параметры медиаполитики (§5.7) и бюджеты §4.4.</summary>
public static class MediaLimits
{
    /// <summary>Длинная сторона полноразмерного фото, px (§5.7).</summary>
    public const int MaxPhotoLongSide = 2048;

    /// <summary>Качество кодирования WebP, ориентир ~80 (§5.7).</summary>
    public const int PhotoQuality = 80;

    /// <summary>Ориентир по размеру фото: 0,2–0,6 МБ (§5.7).</summary>
    public const long TargetPhotoMinBytes = 200 * 1024;

    /// <summary>Ориентир по размеру фото: 0,2–0,6 МБ (§5.7).</summary>
    public const long TargetPhotoMaxBytes = 600 * 1024;

    /// <summary>Максимальный размер полноразмерного фото, 5 МБ (§5.7).</summary>
    public const int MaxPhotoBytes = 5 * 1024 * 1024;

    /// <summary>Длинная сторона превью, px.</summary>
    public const int PreviewLongSide = 480;

    /// <summary>Качество кодирования превью.</summary>
    public const int PreviewQuality = 70;

    /// <summary>Максимальная длительность видео, 180 с (§5.7).</summary>
    public const int MaxVideoDurationMs = 180_000;

    /// <summary>Максимальный размер видео, 200 МБ (§5.7).</summary>
    public const int MaxVideoBytes = 200 * 1024 * 1024;

    /// <summary>Предел по ширине видео: до 1080p (§5.7).</summary>
    public const int MaxVideoWidth = 1920;

    /// <summary>Предел по высоте видео: до 1080p (§5.7).</summary>
    public const int MaxVideoHeight = 1080;

    /// <summary>Предел по частоте кадров видео: 30 fps (§5.7).</summary>
    public const int MaxVideoFrameRate = 30;

    /// <summary>Единственный допустимый формат фото.</summary>
    public const string MimeWebP = "image/webp";

    /// <summary>Единственный допустимый формат видео.</summary>
    public const string MimeWebM = "video/webm";

    /// <summary>Размер куска по умолчанию для проверки целостности (BEP 52, §4.4).</summary>
    public const int DefaultPieceLength = 256 * 1024;
}
