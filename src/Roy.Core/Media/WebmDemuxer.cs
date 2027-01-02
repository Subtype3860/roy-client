using System.Buffers.Binary;

namespace Roy.Core.Media;

/// <summary>Тип дорожки WebM.</summary>
public enum WebmTrackType
{
    /// <summary>Дорожка неизвестного типа: субтитры и служебные элементы.</summary>
    Other,

    /// <summary>Видеодорожка.</summary>
    Video,

    /// <summary>Аудиодорожка.</summary>
    Audio,
}

/// <summary>
/// Дорожка WebM: кодек, параметры кадра и звука. Ключи берутся из манифеста
/// канала или из подписанного события (DM-02, DM-08).
/// </summary>
public sealed record WebmTrackInfo(
    int Number,
    WebmTrackType Type,
    string CodecId,
    string Codec,
    int Width,
    int Height,
    double SampleRate,
    int Channels,
    long DefaultDurationNs)
{
    /// <summary>Длительность кадра по умолчанию, мс.</summary>
    public long DefaultDurationMs => DefaultDurationNs / 1_000_000;
}

/// <summary>
/// Один кадр в контейнере: где лежит в файле, когда показывается и является ли
/// кадр опорным. По кадрам строится лента воспроизведения и перемотка (PL-02, PL-03).
/// </summary>
public sealed record WebmFrame(
    int TrackNumber,
    long TimeMs,
    long DurationMs,
    long Offset,
    long Length,
    bool IsKeyFrame);

/// <summary>
/// Дорожки и кадры файла WebM. Это описание контейнера, а не содержимого:
/// сами кадры декодируются отдельно, в фоновом потоке (PL-03).
/// </summary>
public sealed class WebmTimeline
{
    public WebmTimeline(
        long durationMs,
        long timecodeScaleNs,
        IReadOnlyList<WebmTrackInfo> tracks,
        IReadOnlyList<WebmFrame> frames)
    {
        DurationMs = durationMs;
        TimecodeScaleNs = timecodeScaleNs;
        Tracks = tracks;
        Frames = frames;
    }

    /// <summary>Длительность файла, мс.</summary>
    public long DurationMs { get; }

    /// <summary>Масштаб временных меток EBML, нс на единицу.</summary>
    public long TimecodeScaleNs { get; }

    public IReadOnlyList<WebmTrackInfo> Tracks { get; }

    /// <summary>Кадры обеих дорожек в порядке времени.</summary>
    public IReadOnlyList<WebmFrame> Frames { get; }

    /// <summary>Видеодорожка: в публикациях она одна (§5.7).</summary>
    public WebmTrackInfo? VideoTrack => Tracks.FirstOrDefault(t => t.Type == WebmTrackType.Video);

    /// <summary>Аудиодорожка: в публикациях она одна или отсутствует (§5.7).</summary>
    public WebmTrackInfo? AudioTrack => Tracks.FirstOrDefault(t => t.Type == WebmTrackType.Audio);

    /// <summary>Кадры дорожки в порядке времени.</summary>
    public IReadOnlyList<WebmFrame> FramesOf(int trackNumber)
        => Frames.Where(frame => frame.TrackNumber == trackNumber).ToList();

    /// <summary>
    /// Кадр, ближайший к указанному времени: для перемотки нужен опорный кадр
    /// не позже позиции (PL-03).
    /// </summary>
    public WebmFrame? KeyFrameAtOrBefore(int trackNumber, long timeMs)
        => FramesOf(trackNumber)
            .Where(frame => frame.IsKeyFrame && frame.TimeMs <= timeMs)
            .LastOrDefault();
}

/// <summary>
/// Разбор контейнера WebM (EBML) в список кадров (PL-01, PL-02).
///
/// Разбор свой собственный: внешних библиотек и системного плеера нет.
/// Файл может быть неполным — тогда разбираются только целые кластеры,
/// а остаток дочитывается, когда куски докачаются по P2P.
/// </summary>
public sealed class WebmDemuxer
{
    private const int EbmlHeaderId = 0x1A45DFA3;
    private const int SegmentId = 0x18538067;
    private const int InfoId = 0x1549A966;
    private const int TimecodeScaleId = 0x2AD7B1;
    private const int DurationId = 0x4489;
    private const int TracksId = 0x1654AE6B;
    private const int TrackEntryId = 0xAE;
    private const int TrackNumberId = 0xD7;
    private const int TrackTypeId = 0x83;
    private const int CodecIdId = 0x86;
    private const int CodecPrivateId = 0x63A2;
    private const int DefaultDurationId = 0x23E383;
    private const int VideoId = 0xE0;
    private const int PixelWidthId = 0xB0;
    private const int PixelHeightId = 0xBA;
    private const int AudioId = 0xE1;
    private const int SamplingFrequencyId = 0xB5;
    private const int ChannelsId = 0x9F;
    private const int ClusterId = 0x1F43B675;
    private const int ClusterTimecodeId = 0xE7;
    private const int SimpleBlockId = 0xA3;
    private const int BlockGroupId = 0xA0;
    private const int BlockId = 0xA1;
    private const int BlockDurationId = 0x9B;
    private const int ReferenceBlockId = 0xFB;

    private readonly List<WebmTrackInfo> _tracks = [];
    private readonly List<WebmFrame> _frames = [];

    private long _timecodeScaleNs = 1_000_000;
    private double _durationTicks;
    private int _contentStart;
    private int _nextOffset;

    /// <summary>Разобран ли заголовок файла.</summary>
    public bool Started { get; private set; }

    /// <summary>Число разобранных кадров.</summary>
    public int FrameCount => _frames.Count;

    /// <summary>
    /// Читает заголовок, сегмент, дорожки и длительность. Возвращает false,
    /// если файл не является WebM или повреждён настолько, что разбор невозможен.
    /// </summary>
    public bool TryStart(byte[] data)
    {
        _tracks.Clear();
        _frames.Clear();
        _timecodeScaleNs = 1_000_000;
        _durationTicks = 0;
        Started = false;

        if (data.Length < 4
            || !Ebml.TryReadId(data, 0, out var id, out var idLength)
            || id != EbmlHeaderId)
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
        if (segmentStart >= data.Length
            || !Ebml.TryReadId(data, segmentStart, out id, out idLength)
            || id != SegmentId)
        {
            return false;
        }

        if (!Ebml.TryReadSize(data, segmentStart + idLength, out _, out sizeLength, out _))
        {
            return false;
        }

        _contentStart = segmentStart + idLength + sizeLength;
        _nextOffset = _contentStart;

        ReadHeaders(data);

        // Масштаб меток времени ограничен спецификацией: подделанное значение
        // переполняет расчёт времени кадра и даёт отрицательные метки (AC-13).
        if (_timecodeScaleNs <= 0 || _timecodeScaleNs > 1_000_000_000)
        {
            return false;
        }

        Started = true;
        return true;
    }

    /// <summary>
    /// Разбирает кластеры, доступные в данных, и возвращает позицию, на которой
    /// разбор остановился: там будет продолжение, когда докачаются куски (PL-02).
    /// </summary>
    public int Append(byte[] data)
    {
        if (!Started)
        {
            return _nextOffset;
        }

        var offset = _nextOffset;

        while (offset < data.Length)
        {
            if (!Ebml.TryReadId(data, offset, out var id, out var idLength))
            {
                break;
            }

            if (!Ebml.TryReadSize(data, offset + idLength, out var size, out var sizeLength, out var unknown))
            {
                break;
            }

            var contentStart = offset + idLength + sizeLength;
            if (!unknown && contentStart + size > data.Length)
            {
                // Элемент обрезан: ждём следующих кусков и разбираем его позже.
                break;
            }

            var contentEnd = unknown ? data.Length : contentStart + (int)size;

            if (id == ClusterId)
            {
                ReadCluster(data, contentStart, contentEnd);
            }

            offset = contentEnd;
        }

        _nextOffset = offset;
        return offset;
    }

    /// <summary>Описание разобранного файла.</summary>
    public WebmTimeline Build()
        => new(
            (long)(_durationTicks * _timecodeScaleNs / 1_000_000d),
            _timecodeScaleNs,
            _tracks.ToList(),
            _frames.ToList());

    /// <summary>Читает Info и Tracks: они идут в начале сегмента.</summary>
    private void ReadHeaders(byte[] data)
    {
        var offset = _contentStart;

        while (offset < data.Length)
        {
            if (!Ebml.TryReadId(data, offset, out var id, out var idLength))
            {
                return;
            }

            if (!Ebml.TryReadSize(data, offset + idLength, out var size, out var sizeLength, out var unknown))
            {
                return;
            }

            var contentStart = offset + idLength + sizeLength;
            if (!unknown && contentStart + size > data.Length)
            {
                return;
            }

            var contentEnd = unknown ? data.Length : contentStart + (int)size;

            if (id == InfoId)
            {
                foreach (var child in Ebml.Children(data, contentStart, contentEnd))
                {
                    if (child.Id == TimecodeScaleId)
                    {
                        _timecodeScaleNs = (long)Ebml.ReadUInt(data, child);
                    }
                    else if (child.Id == DurationId)
                    {
                        _durationTicks = Ebml.ReadFloat(data, child);
                    }
                }
            }
            else if (id == TracksId)
            {
                foreach (var entry in Ebml.Children(data, contentStart, contentEnd))
                {
                    if (entry.Id == TrackEntryId)
                    {
                        ReadTrack(data, entry);
                    }
                }
            }
            else if (id == ClusterId)
            {
                // Дальше идут кластеры: их разбирает Append.
                _nextOffset = offset;
                return;
            }

            offset = contentEnd;
        }

        _nextOffset = offset;
    }

    private void ReadTrack(byte[] data, Ebml.Element entry)
    {
        var number = 0;
        var type = 0;
        string? codecId = null;
        var width = 0;
        var height = 0;
        double sampleRate = 0;
        var channels = 0;
        long defaultDuration = 0;

        foreach (var field in Ebml.Children(data, entry.ContentStart, entry.ContentEnd))
        {
            switch (field.Id)
            {
                case TrackNumberId:
                    number = (int)Ebml.ReadUInt(data, field);
                    break;

                case TrackTypeId:
                    type = (int)Ebml.ReadUInt(data, field);
                    break;

                case CodecIdId:
                    codecId = Ebml.ReadString(data, field);
                    break;

                case DefaultDurationId:
                    defaultDuration = (long)Ebml.ReadUInt(data, field);
                    break;

                case VideoId:
                    foreach (var pixel in Ebml.Children(data, field.ContentStart, field.ContentEnd))
                    {
                        if (pixel.Id == PixelWidthId)
                        {
                            width = (int)Ebml.ReadUInt(data, pixel);
                        }
                        else if (pixel.Id == PixelHeightId)
                        {
                            height = (int)Ebml.ReadUInt(data, pixel);
                        }
                    }

                    break;

                case AudioId:
                    foreach (var field2 in Ebml.Children(data, field.ContentStart, field.ContentEnd))
                    {
                        if (field2.Id == SamplingFrequencyId)
                        {
                            sampleRate = Ebml.ReadFloat(data, field2);
                        }
                        else if (field2.Id == ChannelsId)
                        {
                            channels = (int)Ebml.ReadUInt(data, field2);
                        }
                    }

                    break;
            }
        }

        var trackType = type switch
        {
            1 => WebmTrackType.Video,
            2 => WebmTrackType.Audio,
            _ => WebmTrackType.Other,
        };

        _tracks.Add(new WebmTrackInfo(
            number,
            trackType,
            codecId ?? string.Empty,
            NormalizeCodec(codecId),
            width,
            height,
            sampleRate,
            channels,
            defaultDuration));
    }

    /// <summary>Читает кластер: время метки, простые блоки и группы блоков.</summary>
    private void ReadCluster(byte[] data, int start, int end)
    {
        long clusterTimecode = 0;

        foreach (var child in Ebml.Children(data, start, end))
        {
            if (child.Id == ClusterTimecodeId)
            {
                var raw = Ebml.ReadUInt(data, child);

                // Метка кластера задаётся файлом: значение, не помещающееся в
                // знаковое число, означает повреждённый файл (AC-13).
                if (raw > long.MaxValue)
                {
                    return;
                }

                clusterTimecode = (long)raw;
                continue;
            }

            if (child.Id == SimpleBlockId)
            {
                ReadBlock(data, child.ContentStart, child.ContentEnd, clusterTimecode, null, null);
            }
            else if (child.Id == BlockGroupId)
            {
                ReadBlockGroup(data, child, clusterTimecode);
            }
        }
    }

    private void ReadBlockGroup(byte[] data, Ebml.Element group, long clusterTimecode)
    {
        int blockStart = 0;
        int blockEnd = 0;
        long durationTicks = 0;
        var hasReference = false;
        var hasBlock = false;

        foreach (var child in Ebml.Children(data, group.ContentStart, group.ContentEnd))
        {
            switch (child.Id)
            {
                case BlockId:
                    blockStart = child.ContentStart;
                    blockEnd = child.ContentEnd;
                    hasBlock = true;
                    break;

                case BlockDurationId:
                    durationTicks = (long)Ebml.ReadUInt(data, child);
                    break;

                case ReferenceBlockId:
                    hasReference = true;
                    break;
            }
        }

        if (hasBlock)
        {
            // В группе блоков опорным считается кадр без ссылки на предыдущие.
            ReadBlock(data, blockStart, blockEnd, clusterTimecode, durationTicks, !hasReference);
        }
    }

    /// <summary>
    /// Читает блок: номер дорожки, относительное время, признак опорного кадра
    /// и сами данные с учётом ладинга.
    /// </summary>
    private void ReadBlock(
        byte[] data,
        int start,
        int end,
        long clusterTimecode,
        long? durationTicks,
        bool? groupKeyFrame)
    {
        if (!Ebml.TryReadSize(data, start, out var trackNumber, out var trackLength, out _))
        {
            return;
        }

        var cursor = start + trackLength;
        if (cursor + 3 > end)
        {
            return;
        }

        // Метка времени блока внутри кластера знаковая (Matroska), но блок не может
        // идти раньше своего кластера: отрицательное смещение — повреждённый файл.
        var relative = (short)BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(cursor, 2));
        if (relative < 0)
        {
            return;
        }

        cursor += 2;

        var flags = data[cursor];
        cursor += 1;

        var lacing = (flags >> 1) & 0x03;

        // В простом блоке признак опорного кадра стоит в байте флагов,
        // в группе блоков — в отсутствии ссылки на предыдущие кадры.
        var isKeyFrame = groupKeyFrame ?? (flags & 0x80) != 0;

        var track = _tracks.FirstOrDefault(t => t.Number == (int)trackNumber);
        var defaultDuration = track?.DefaultDurationNs ?? 0;

        if (lacing == 0)
        {
            AddFrame((int)trackNumber, clusterTimecode, relative, durationTicks, defaultDuration, isKeyFrame, cursor, end - cursor);
            return;
        }

        // Ладинг: в блоке несколько кадров одной дорожки.
        var frameCount = data[cursor] + 1;
        cursor += 1;

var sizes = new List<long>(frameCount);
        if (lacing == 1)
        {
            // Xiph: размеры кодируются суммой байт с признаком продолжения.
            for (var index = 0; index < frameCount - 1; index++)
            {
                long size = 0;
                while (cursor < end)
                {
                    var b = data[cursor++];
                    size += b;
                    if (b != 255)
                    {
                        break;
                    }
                }

                sizes.Add(size);
            }
        }
        else if (lacing == 2)
        {
            // Фиксированный размер: все кадры, кроме последнего, одного размера.
            var total = end - cursor;
            var size = total / frameCount;
            for (var index = 0; index < frameCount - 1; index++)
            {
                sizes.Add(size);
            }
        }
        else
        {
            // EBML: размер первого кадра задан vint, остальные — разности.
            if (!Ebml.TryReadSize(data, cursor, out var first, out var sizeLength, out _))
            {
                return;
            }

            cursor += sizeLength;
            sizes.Add((long)first);

            long previous = first;
            for (var index = 1; index < frameCount - 1; index++)
            {
                if (!Ebml.TryReadSize(data, cursor, out var size, out sizeLength, out _))
                {
                    return;
                }

                cursor += sizeLength;
                previous += (long)size;
                sizes.Add(previous);
            }
        }

        var frameTime = clusterTimecode;
        for (var index = 0; index < frameCount; index++)
        {
            // Последний кадр ладинга занимает остаток блока.
            var size = index < sizes.Count ? sizes[index] : end - cursor;

            // Границы кадра проверяются в длинной арифметике: сложение может
            // переполниться и выпустить кадр за пределы файла (AC-13).
            if (size < 0 || (long)cursor + size > end)
            {
                break;
            }

            AddFrame(
                (int)trackNumber,
                frameTime,
                relative,
                durationTicks,
                defaultDuration,
                isKeyFrame && index == 0,
                cursor,
                (int)size);

            cursor += (int)size;
        }
    }

    private void AddFrame(
        int trackNumber,
        long clusterTimecode,
        long relativeTimecode,
        long? durationTicks,
        long defaultDuration,
        bool isKeyFrame,
        int offset,
        int length)
    {
        var ticks = clusterTimecode + relativeTimecode;

        // Метка времени задаётся файлом: кадр раньше начала или дальше предела
        // означает повреждённый файл — такой кадр пропускаем (AC-13).
        if (!TryToMilliseconds(ticks, _timecodeScaleNs, out var timeMs))
        {
            return;
        }

        long durationMs;
        if (durationTicks is { } explicitDuration)
        {
            durationMs = TryToMilliseconds(explicitDuration, _timecodeScaleNs, out var explicitMs)
                ? explicitMs
                : 0;
        }
        else
        {
            durationMs = defaultDuration / 1_000_000;
        }

        _frames.Add(new WebmFrame(trackNumber, timeMs, durationMs, offset, length, isKeyFrame));
    }

    /// <summary>Предел метки времени кадра, мс: сутки.</summary>
    private const long MaxFrameTimeMs = 24L * 60 * 60 * 1000;

    /// <summary>
    /// Переводит метку времени в миллисекунды без переполнения. False — метка
    /// неразумна: файл повреждён, кадр брать нельзя (AC-13).
    /// </summary>
    private static bool TryToMilliseconds(long ticks, long scaleNs, out long timeMs)
    {
        timeMs = 0;

        if (ticks < 0 || scaleNs <= 0 || ticks > long.MaxValue / scaleNs)
        {
            return false;
        }

        timeMs = ticks * scaleNs / 1_000_000;
        return timeMs <= MaxFrameTimeMs;
    }

    /// <summary>Кодек EBML к короткому имени: V_VP9 → vp9, A_OPUS → opus.</summary>
    private static string NormalizeCodec(string? codecId)
    {
        if (string.IsNullOrEmpty(codecId))
        {
            return string.Empty;
        }

        var value = codecId.Trim();
        if (value.StartsWith("V_", StringComparison.Ordinal) || value.StartsWith("A_", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        return value.ToLowerInvariant();
    }
}
