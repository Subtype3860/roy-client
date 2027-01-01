using System.Buffers.Binary;

namespace Roy.Core.Media;

/// <summary>Результат структурной проверки медиафайла (§5.8).</summary>
public sealed record MediaValidationResult(
    bool Accepted,
    string? Error,
    int Width = 0,
    int Height = 0,
    long DurationMs = 0,
    string? VideoCodec = null,
    string? AudioCodec = null,
    IReadOnlyList<string>? Notes = null)
{
    /// <summary>Замечания: найденные, но допустимые элементы (например, метаданные исходника).</summary>
    public IReadOnlyList<string> NotesList => Notes ?? [];
}

/// <summary>
/// Структурная проверка медиа: сигнатура, контейнер, кодеки и лимиты (§5.8).
/// Проверка локальная, работает офлайн и не требует внешних сканеров.
/// </summary>
public static class MediaValidator
{
    /// <summary>Проверка фото: только статичный WebP, без EXIF/XMP/ICC и анимации (§5.7, §5.8).</summary>
    public static MediaValidationResult ValidatePhoto(ReadOnlySpan<byte> data)
    {
        if (data.Length > MediaLimits.MaxPhotoBytes)
        {
            return Rejected($"Файл больше {MediaLimits.MaxPhotoBytes / (1024 * 1024)} МБ (§5.7).");
        }

        if (!WebPFormat.TryRead(data, out var info))
        {
            return Rejected("Файл не является корректным WebP: повреждена сигнатура или структура RIFF.");
        }

        if (info.IsAnimated)
        {
            return Rejected("Анимированный WebP запрещён (§5.7).");
        }

        if (info.Width <= 0 || info.Height <= 0)
        {
            return Rejected("Размер изображения не определён.");
        }

        var notes = new List<string>();
        if (info.HasExif)
        {
            notes.Add("EXIF");
        }

        if (info.HasXmp)
        {
            notes.Add("XMP");
        }

        if (info.HasIcc)
        {
            notes.Add("ICC");
        }

        return new MediaValidationResult(true, null, info.Width, info.Height, Notes: notes);
    }

    /// <summary>
    /// Проверка видео: контейнер WebM (EBML), кодеки из белого списка, длительность и размер (§5.8).
    /// Базовый профиль публикации — VP9 + Opus; AV1 отключён до подтверждения на всех P0-ОС (§5.7).
    /// </summary>
    public static MediaValidationResult ValidateVideo(byte[] data)
    {
        if (data.Length > MediaLimits.MaxVideoBytes)
        {
            return Rejected($"Файл больше {MediaLimits.MaxVideoBytes / (1024 * 1024)} МБ (§5.7).");
        }

        if (!WebMFormat.TryRead(data, out var info))
        {
            return Rejected("Файл не является корректным WebM: повреждена структура EBML.");
        }

        if (info.SubtitleTracks > 0)
        {
            return Rejected("Субтитры не допускаются в публикациях (§5.7).");
        }

        if (info.HasChapters)
        {
            return Rejected("Главы не допускаются в публикациях (§5.7).");
        }

        if (info.HasAttachments)
        {
            return Rejected("Вложения не допускаются в публикациях (§5.7).");
        }

        if (info.VideoTracks == 0)
        {
            return Rejected("В файле нет видеодорожки.");
        }

        if (info.VideoTracks > 1 || info.AudioTracks > 1)
        {
            return Rejected("Допустима не более одной видеодорожки и одной аудиодорожки (§5.7).");
        }

        var videoCodec = NormalizeCodec(info.VideoCodec);
        if (!string.Equals(videoCodec, MediaCodecs.VideoVp9, StringComparison.Ordinal))
        {
            return Rejected(
                $"Видеокодек {info.VideoCodec} не входит в базовый профиль публикации: обязателен VP9 (§5.7).");
        }

        var audioCodec = NormalizeCodec(info.AudioCodec);
        if (info.AudioTracks == 1 && !string.Equals(audioCodec, MediaCodecs.AudioOpus, StringComparison.Ordinal))
        {
            return Rejected(
                $"Аудиокодек {info.AudioCodec} не входит в базовый профиль публикации: обязателен Opus (§5.7).");
        }

        if (info.DurationMs > MediaLimits.MaxVideoDurationMs)
        {
            return Rejected($"Длительность больше {MediaLimits.MaxVideoDurationMs / 1000} с (§5.7).");
        }

        if (info.Width > MediaLimits.MaxVideoWidth || info.Height > MediaLimits.MaxVideoHeight)
        {
            return Rejected("Разрешение выше 1080p не допускается (§5.7).");
        }

        if (info.FrameRate > MediaLimits.MaxVideoFrameRate)
        {
            return Rejected($"Частота кадров выше {MediaLimits.MaxVideoFrameRate} fps не допускается (§5.7).");
        }

        return new MediaValidationResult(
            true,
            null,
            info.Width,
            info.Height,
            info.DurationMs,
            videoCodec,
            info.AudioTracks == 1 ? audioCodec : null);
    }

    /// <summary>
    /// Проверка исходника видео до открытия редактора (§5.8, шаг 2, SC-01):
    /// контейнер читается, видеодорожка одна, кодек известен встроенному декодеру.
    ///
    /// Пределы публикации (180 с, 200 МБ, 30 fps, 1080p) к исходнику не применяются:
    /// их проверяет результат конвертации, а длинный ролик пользователь обрезает
    /// сам, иначе публикация не продолжается (MD-17).
    /// </summary>
    public static MediaValidationResult ValidateVideoSource(byte[] data)
    {
        if (data.Length > MediaLimits.MaxVideoSourceBytes)
        {
            return Rejected($"Исходный файл больше {MediaLimits.MaxVideoSourceBytes / (1024 * 1024)} МБ.");
        }

        if (!WebMFormat.TryRead(data, out var info))
        {
            return Rejected("Файл не является корректным WebM: повреждена структура EBML.");
        }

        if (info.VideoTracks == 0)
        {
            return Rejected("В файле нет видеодорожки.");
        }

        var codec = NormalizeCodec(info.VideoCodec);
        if (!string.Equals(codec, MediaCodecs.VideoVp9, StringComparison.Ordinal))
        {
            return Rejected(
                $"Видеокодек {info.VideoCodec} встроенным декодером не читается: поддерживается только VP9 в WebM.");
        }

        if (info.DurationMs > MediaLimits.MaxVideoSourceDurationMs)
        {
            return Rejected(
                $"Исходный ролик длиннее {MediaLimits.MaxVideoSourceDurationMs / 60_000} мин: выберите отрезок короче.");
        }

        // Лишние дорожки, главы и вложения при конвертации удаляются (MD-16).
        var notes = new List<string>();
        if (info.VideoTracks > 1)
        {
            notes.Add("лишние видеодорожки");
        }

        if (info.AudioTracks > 1)
        {
            notes.Add("лишние аудиодорожки");
        }

        if (info.SubtitleTracks > 0)
        {
            notes.Add("субтитры");
        }

        if (info.HasChapters)
        {
            notes.Add("главы");
        }

        if (info.HasAttachments)
        {
            notes.Add("вложения");
        }

        return new MediaValidationResult(
            true,
            null,
            info.Width,
            info.Height,
            info.DurationMs,
            codec,
            null,
            notes);
    }

    private static MediaValidationResult Rejected(string error) => new(false, error);

    /// <summary>Кодек EBML к короткому имени профиля: V_VP9 → vp9, A_OPUS → opus.</summary>
    private static string? NormalizeCodec(string? codec)
    {
        if (string.IsNullOrEmpty(codec))
        {
            return null;
        }

        var value = codec.Trim();
        if (value.StartsWith("V_", StringComparison.Ordinal) || value.StartsWith("A_", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        return value.ToLowerInvariant();
    }
}

/// <summary>Сведения о файле WebP, прочитанные из контейнера RIFF.</summary>
public sealed record WebPInfo(
    int Width,
    int Height,
    bool IsAnimated,
    bool IsLossless,
    bool HasExif,
    bool HasXmp,
    bool HasIcc);

/// <summary>Разбор контейнера WebP: сигнатура RIFF, чанки, размеры кадра.</summary>
public static class WebPFormat
{
    private static ReadOnlySpan<byte> Riff => "RIFF"u8;

    private static ReadOnlySpan<byte> Webp => "WEBP"u8;

    public static bool TryRead(ReadOnlySpan<byte> data, out WebPInfo info)
    {
        info = new WebPInfo(0, 0, false, false, false, false, false);

        if (data.Length < 16)
        {
            return false;
        }

        if (!data[..4].SequenceEqual(Riff) || !data[8..12].SequenceEqual(Webp))
        {
            return false;
        }

        var width = 0;
        var height = 0;
        var animated = false;
        var lossless = false;
        var hasExif = false;
        var hasXmp = false;
        var hasIcc = false;

        var offset = 12;
        while (offset + 8 <= data.Length)
        {
            var fourcc = data.Slice(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            var payload = offset + 8;

            if (size > int.MaxValue || payload + size > data.Length)
            {
                // Повреждённый чанк: структура файла недостоверна.
                return false;
            }

            switch (fourcc[0])
            {
                case (byte)'V' when fourcc[1] == (byte)'P' && fourcc[2] == (byte)'8':
                    if (fourcc[3] == (byte)' ')
                    {
                        if (!TryReadLossy(data.Slice(payload, (int)size), out var lossyWidth, out var lossyHeight))
                        {
                            return false;
                        }

                        width = lossyWidth;
                        height = lossyHeight;
                    }
                    else if (fourcc[3] == (byte)'L')
                    {
                        if (!TryReadLossless(data.Slice(payload, (int)size), out var losslessWidth, out var losslessHeight))
                        {
                            return false;
                        }

                        width = losslessWidth;
                        height = losslessHeight;
                        lossless = true;
                    }
                    else if (fourcc[3] == (byte)'X')
                    {
                        if (!TryReadExtended(data.Slice(payload, (int)size), out var extWidth, out var extHeight))
                        {
                            return false;
                        }

                        width = extWidth;
                        height = extHeight;
                    }

                    break;

                case (byte)'A' when fourcc[1] == (byte)'N' && fourcc[2] == (byte)'I' && fourcc[3] == (byte)'M':
                    animated = true;
                    break;

                case (byte)'A' when fourcc[1] == (byte)'N' && fourcc[2] == (byte)'M' && fourcc[3] == (byte)'F':
                    animated = true;
                    break;

                case (byte)'E' when fourcc[1] == (byte)'X' && fourcc[2] == (byte)'I' && fourcc[3] == (byte)'F':
                    hasExif = true;
                    break;

                case (byte)'X' when fourcc[1] == (byte)'M' && fourcc[2] == (byte)'P' && fourcc[3] == (byte)' ':
                    hasXmp = true;
                    break;

                case (byte)'I' when fourcc[1] == (byte)'C' && fourcc[2] == (byte)'C' && fourcc[3] == (byte)'P':
                    hasIcc = true;
                    break;
            }

            // Чанки выровнены по двум байтам.
            offset = payload + (int)size + (int)(size % 2);
        }

        info = new WebPInfo(width, height, animated, lossless, hasExif, hasXmp, hasIcc);
        return true;
    }

    /// <summary>Кадр VP8 (lossy): синхрокод 0x9D 0x01 0x2A, размеры по 14 бит.</summary>
    private static bool TryReadLossy(ReadOnlySpan<byte> payload, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (payload.Length < 10)
        {
            return false;
        }

        if (payload[3] != 0x9D || payload[4] != 0x01 || payload[5] != 0x2A)
        {
            return false;
        }

        width = BinaryPrimitives.ReadUInt16LittleEndian(payload[6..8]) & 0x3FFF;
        height = BinaryPrimitives.ReadUInt16LittleEndian(payload[8..10]) & 0x3FFF;
        return true;
    }

    /// <summary>Кадр VP8L (lossless): 14 бит ширины и 14 бит высоты.</summary>
    private static bool TryReadLossless(ReadOnlySpan<byte> payload, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (payload.Length < 5 || payload[0] != 0x2F)
        {
            return false;
        }

        var bits = BinaryPrimitives.ReadUInt32LittleEndian(payload[1..5]);
        width = (int)(bits & 0x3FFF) + 1;
        height = (int)((bits >> 14) & 0x3FFF) + 1;
        return true;
    }

    /// <summary>Расширенный формат VP8X: размер полотна по 24 бита.</summary>
    private static bool TryReadExtended(ReadOnlySpan<byte> payload, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (payload.Length < 10)
        {
            return false;
        }

        width = (payload[4] | (payload[5] << 8) | (payload[6] << 16)) + 1;
        height = (payload[7] | (payload[8] << 8) | (payload[9] << 16)) + 1;
        return true;
    }
}

/// <summary>Сведения о файле WebM, прочитанные из контейнера EBML.</summary>
public sealed record WebMInfo(
    int Width,
    int Height,
    long DurationMs,
    string? VideoCodec,
    string? AudioCodec,
    int VideoTracks,
    int AudioTracks,
    int SubtitleTracks,
    bool HasChapters,
    bool HasAttachments,
    double FrameRate);

/// <summary>Разбор контейнера WebM (EBML): дорожки, кодеки, длительность.</summary>
public static class WebMFormat
{
    private const int EbmlHeaderId = 0x1A45DFA3;
    private const int SegmentId = 0x18538067;
    private const int InfoId = 0x1549A966;
    private const int TracksId = 0x1654AE6B;
    private const int TrackEntryId = 0xAE;
    private const int TrackTypeId = 0x83;
    private const int CodecIdId = 0x86;
    private const int PixelWidthId = 0xB0;
    private const int PixelHeightId = 0xBA;
    private const int DefaultDurationId = 0x23E383;
    private const int TimecodeScaleId = 0x2AD7B1;
    private const int DurationId = 0x4489;
    private const int VideoElementId = 0xE0;
    private const int ChaptersId = 0x1043A770;
    private const int AttachmentsId = 0x1941A469;

    public static bool TryRead(byte[] data, out WebMInfo info)
    {
        info = new WebMInfo(0, 0, 0, null, null, 0, 0, 0, false, false, 0);

        if (data.Length < 4)
        {
            return false;
        }

        if (!Ebml.TryReadId(data, 0, out var id, out var idLength) || id != EbmlHeaderId)
        {
            return false;
        }

        if (!Ebml.TryReadSize(data, idLength, out var headerSize, out var sizeLength, out _))
        {
            return false;
        }

        // Размер заголовка задаётся файлом: значение вне файла — отказ (AC-13).
        if (headerSize < 0 || headerSize > data.Length)
        {
            return false;
        }

        var segmentStart = idLength + sizeLength + (int)headerSize;
        if (!Ebml.TryReadId(data, segmentStart, out id, out idLength) || id != SegmentId)
        {
            return false;
        }

        if (!Ebml.TryReadSize(data, segmentStart + idLength, out var segmentSize, out sizeLength, out var unknownSize))
        {
            return false;
        }

        var contentStart = segmentStart + idLength + sizeLength;
        var contentEnd = unknownSize || segmentSize <= 0 || contentStart + segmentSize > data.Length
            ? data.Length
            : contentStart + (int)segmentSize;

        var timecodeScale = 1_000_000L;
        double duration = 0;
        var width = 0;
        var height = 0;
        var videoCodec = (string?)null;
        var audioCodec = (string?)null;
        var videoTracks = 0;
        var audioTracks = 0;
        var subtitleTracks = 0;
        var hasChapters = false;
        var hasAttachments = false;
        var frameRate = 0d;

        foreach (var element in Ebml.Children(data, contentStart, contentEnd))
        {
            switch (element.Id)
            {
                case InfoId:
                    foreach (var child in Ebml.Children(data, element.ContentStart, element.ContentEnd))
                    {
                        if (child.Id == TimecodeScaleId)
                        {
                            timecodeScale = (long)Ebml.ReadUInt(data, child);
                        }
                        else if (child.Id == DurationId)
                        {
                            duration = Ebml.ReadFloat(data, child);
                        }
                    }

                    break;

                case TracksId:
                    foreach (var track in Ebml.Children(data, element.ContentStart, element.ContentEnd))
                    {
                        if (track.Id != TrackEntryId)
                        {
                            continue;
                        }

                        var trackType = 0;
                        string? codec = null;
                        var trackWidth = 0;
                        var trackHeight = 0;
                        long defaultDuration = 0;

                        foreach (var field in Ebml.Children(data, track.ContentStart, track.ContentEnd))
                        {
                            if (field.Id == TrackTypeId)
                            {
                                trackType = (int)Ebml.ReadUInt(data, field);
                            }
                            else if (field.Id == CodecIdId)
                            {
                                codec = Ebml.ReadString(data, field);
                            }
                            else if (field.Id == PixelWidthId)
                            {
                                trackWidth = (int)Ebml.ReadUInt(data, field);
                            }
                            else if (field.Id == PixelHeightId)
                            {
                                trackHeight = (int)Ebml.ReadUInt(data, field);
                            }
                            else if (field.Id == DefaultDurationId)
                            {
                                defaultDuration = (long)Ebml.ReadUInt(data, field);
                            }
                            else if (field.Id == VideoElementId)
                            {
                                // Размеры кадра лежат внутри элемента Video.
                                foreach (var pixel in Ebml.Children(data, field.ContentStart, field.ContentEnd))
                                {
                                    if (pixel.Id == PixelWidthId)
                                    {
                                        trackWidth = (int)Ebml.ReadUInt(data, pixel);
                                    }
                                    else if (pixel.Id == PixelHeightId)
                                    {
                                        trackHeight = (int)Ebml.ReadUInt(data, pixel);
                                    }
                                }
                            }
                        }

                        switch (trackType)
                        {
                            case 1:
                                videoTracks++;
                                videoCodec = codec;
                                width = trackWidth;
                                height = trackHeight;
                                if (defaultDuration > 0)
                                {
                                    frameRate = 1_000_000_000d / defaultDuration;
                                }

                                break;

                            case 2:
                                audioTracks++;
                                audioCodec = codec;
                                break;

                            default:
                                subtitleTracks++;
                                break;
                        }
                    }

                    break;

                case ChaptersId:
                    hasChapters = true;
                    break;

                case AttachmentsId:
                    hasAttachments = true;
                    break;
            }
        }

        var durationMs = (long)(duration * timecodeScale / 1_000_000d);
        info = new WebMInfo(
            width,
            height,
            durationMs,
            videoCodec,
            audioCodec,
            videoTracks,
            audioTracks,
            subtitleTracks,
            hasChapters,
            hasAttachments,
            frameRate);
        return true;
    }
}

/// <summary>Минимальный разбор EBML: идентификаторы элементов и переменный размер.</summary>
internal static class Ebml
{
    internal readonly record struct Element(int Id, long Size, int ContentStart, int ContentEnd);

    internal static bool TryReadId(ReadOnlySpan<byte> data, int offset, out int id, out int length)
    {
        id = 0;
        length = 0;

        if (offset < 0 || offset >= data.Length)
        {
            return false;
        }

        var first = data[offset];
        int size;
        if (first >= 0x80)
        {
            size = 1;
        }
        else if (first >= 0x40)
        {
            size = 2;
        }
        else if (first >= 0x20)
        {
            size = 3;
        }
        else if (first >= 0x10)
        {
            size = 4;
        }
        else
        {
            return false;
        }

        if (offset + size > data.Length)
        {
            return false;
        }

        for (var i = 0; i < size; i++)
        {
            id = (id << 8) | data[offset + i];
        }

        length = size;
        return true;
    }

    internal static bool TryReadSize(ReadOnlySpan<byte> data, int offset, out long size, out int length, out bool unknown)
    {
        size = 0;
        length = 0;
        unknown = false;

        if (offset < 0 || offset >= data.Length)
        {
            return false;
        }

        var first = data[offset];
        int width;
        if (first >= 0x80)
        {
            width = 1;
        }
        else if (first >= 0x40)
        {
            width = 2;
        }
        else if (first >= 0x20)
        {
            width = 3;
        }
        else if (first >= 0x10)
        {
            width = 4;
        }
        else if (first >= 0x08)
        {
            width = 5;
        }
        else if (first >= 0x04)
        {
            width = 6;
        }
        else if (first >= 0x02)
        {
            width = 7;
        }
        else
        {
            width = 8;
        }

        if (offset + width > data.Length)
        {
            return false;
        }

        var value = (long)(first & (0xFF >> width));
        var allOnes = value == (long)(0xFF >> width);

        for (var i = 1; i < width; i++)
        {
            value = (value << 8) | data[offset + i];
            allOnes = allOnes && data[offset + i] == 0xFF;
        }

        size = value;
        length = width;
        unknown = allOnes;
        return true;
    }

    internal static IEnumerable<Element> Children(byte[] data, int start, int end)
    {
        var offset = start;

        while (offset >= 0 && offset < end)
        {
            if (!TryReadId(data, offset, out var id, out var idLength))
            {
                yield break;
            }

            if (!TryReadSize(data, offset + idLength, out var size, out var sizeLength, out var unknown))
            {
                yield break;
            }

            var contentStart = offset + idLength + sizeLength;
            var contentEnd = unknown || size <= 0 ? end : contentStart + (int)Math.Min(size, end - contentStart);

            if (contentStart > end)
            {
                yield break;
            }

            yield return new Element(id, size, contentStart, Math.Min(contentEnd, end));

            if (contentEnd <= offset)
            {
                yield break;
            }

            offset = contentEnd;
        }
    }

    internal static ulong ReadUInt(ReadOnlySpan<byte> data, Element element)
    {
        if (element.ContentStart < 0 || element.ContentEnd < element.ContentStart || element.ContentEnd > data.Length)
        {
            return 0;
        }

        var span = data.Slice(element.ContentStart, element.ContentEnd - element.ContentStart);
        ulong value = 0;
        foreach (var b in span)
        {
            value = (value << 8) | b;
        }

        return value;
    }

    internal static double ReadFloat(ReadOnlySpan<byte> data, Element element)
    {
        if (element.ContentStart < 0 || element.ContentEnd < element.ContentStart || element.ContentEnd > data.Length)
        {
            return 0;
        }

        var span = data.Slice(element.ContentStart, element.ContentEnd - element.ContentStart);
        if (span.Length == 4)
        {
            return BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(span));
        }

        if (span.Length == 8)
        {
            return BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(span));
        }

        return 0;
    }

    internal static string ReadString(ReadOnlySpan<byte> data, Element element)
    {
        if (element.ContentStart < 0 || element.ContentEnd < element.ContentStart || element.ContentEnd > data.Length)
        {
            return string.Empty;
        }

        var span = data.Slice(element.ContentStart, element.ContentEnd - element.ContentStart);
        return System.Text.Encoding.UTF8.GetString(span).TrimEnd('\0');
    }
}
