using System.Buffers.Binary;

namespace Roy.Core.Media;

/// <summary>
/// Сборка контейнера WebM с дорожками VP9 и Opus (§5.7).
/// Контейнер пишется без внешних библиотек; готовый файл проходит проверку
/// `MediaValidator.ValidateVideo` — профиль публикации подтверждается целиком.
/// </summary>
public sealed class WebmWriter
{
    private const int EbmlHeaderId = 0x1A45DFA3;
    private const int SegmentId = 0x18538067;
    private const int InfoId = 0x1549A966;
    private const int TimecodeScaleId = 0x2AD7B1;
    private const int DurationId = 0x4489;
    private const int MuxingAppId = 0x4D80;
    private const int WritingAppId = 0x5741;
    private const int TracksId = 0x1654AE6B;
    private const int TrackEntryId = 0xAE;
    private const int TrackNumberId = 0xD7;
    private const int TrackUidId = 0x73C5;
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

    /// <summary>
    /// Предел размаха кластера, мс: смещение блока внутри кластера хранится
    /// в 16 битах, поэтому кластер не может быть длиннее получаса.
    /// </summary>
    private const int MaxClusterSpanMs = 30_000;

    private readonly List<Frame> _frames = [];
    private readonly int _width;
    private readonly int _height;
    private readonly int _frameRate;
    private readonly int _audioSampleRate;
    private readonly int _audioChannels;

    public WebmWriter(
        int width,
        int height,
        int frameRate = DefaultFrameRate,
        int audioSampleRate = 48_000,
        int audioChannels = 2)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Размеры кадра должны быть положительными.");
        }

        _width = width;
        _height = height;
        _frameRate = frameRate <= 0 ? 30 : frameRate;
        _audioSampleRate = audioSampleRate;
        _audioChannels = audioChannels;
    }

    public const int DefaultFrameRate = 30;

    /// <summary>Есть ли аудиодорожка.</summary>
    public bool HasAudio { get; private set; }

    /// <summary>Длительность записанного потока, мс.</summary>
    public long DurationMs { get; private set; }

    /// <summary>Добавляет кадр VP9.</summary>
    public void WriteVideoFrame(byte[] frame, int timestampMs, bool isKeyFrame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        _frames.Add(new Frame(1, timestampMs, isKeyFrame, frame));
        DurationMs = Math.Max(DurationMs, timestampMs);
    }

    /// <summary>Добавляет пакет Opus.</summary>
    public void WriteAudioPacket(byte[] packet, int timestampMs)
    {
        ArgumentNullException.ThrowIfNull(packet);
        HasAudio = true;
        _frames.Add(new Frame(2, timestampMs, false, packet));
        DurationMs = Math.Max(DurationMs, timestampMs);
    }

    /// <summary>Собирает готовый файл WebM.</summary>
    public byte[] ToArray()
    {
        var header = BuildHeader();
        var segment = BuildSegment();
        return [.. header, .. segment];
    }

    private byte[] BuildHeader()
    {
        var content = new List<byte>();
        content.AddRange(Element(0x4286, UInt(1)));   // EBMLVersion
        content.AddRange(Element(0x42F7, UInt(1)));   // EBMLReadVersion
        content.AddRange(Element(0x42F2, UInt(4)));   // EBMLMaxIDLength
        content.AddRange(Element(0x42F3, UInt(8)));   // EBMLMaxSizeLength
        content.AddRange(Element(0x4282, "webm"u8.ToArray())); // DocType
        content.AddRange(Element(0x4287, UInt(4)));   // DocTypeVersion
        content.AddRange(Element(0x4285, UInt(2)));   // DocTypeReadVersion
        return Element(EbmlHeaderId, [.. content]);
    }

    private byte[] BuildSegment()
    {
        var content = new List<byte>();
        content.AddRange(BuildInfo());
        content.AddRange(BuildTracks());
        content.AddRange(BuildClusters());
        return Element(SegmentId, [.. content]);
    }

    private byte[] BuildInfo()
    {
        var content = new List<byte>();
        content.AddRange(Element(TimecodeScaleId, UInt(1_000_000))); // миллисекунды
        content.AddRange(Element(MuxingAppId, "Roy"u8.ToArray()));
        content.AddRange(Element(WritingAppId, "Roy"u8.ToArray()));
        content.AddRange(Element(DurationId, Float64(DurationMs)));
        return Element(InfoId, [.. content]);
    }

    private byte[] BuildTracks()
    {
        var video = new List<byte>();
        video.AddRange(Element(TrackNumberId, UInt(1)));
        video.AddRange(Element(TrackUidId, UInt(1)));
        video.AddRange(Element(TrackTypeId, UInt(1)));           // видео
        video.AddRange(Element(CodecIdId, "V_VP9"u8.ToArray()));
        // Длительность кадра округляется вверх: иначе расчётная частота чуть выше 30 fps.
        var defaultDuration = (1_000_000_000L + _frameRate - 1) / _frameRate;
        video.AddRange(Element(DefaultDurationId, UInt(defaultDuration)));
        var videoElement = new List<byte>();
        videoElement.AddRange(Element(PixelWidthId, UInt((uint)_width)));
        videoElement.AddRange(Element(PixelHeightId, UInt((uint)_height)));
        video.AddRange(Element(VideoId, [.. videoElement]));
        var videoEntry = Element(TrackEntryId, [.. video]);

        var tracks = new List<byte>();
        tracks.AddRange(videoEntry);

        if (HasAudio)
        {
            var audio = new List<byte>();
            audio.AddRange(Element(TrackNumberId, UInt(2)));
            audio.AddRange(Element(TrackUidId, UInt(2)));
            audio.AddRange(Element(TrackTypeId, UInt(2)));       // аудио
            audio.AddRange(Element(CodecIdId, "A_OPUS"u8.ToArray()));
            audio.AddRange(Element(CodecPrivateId, OpusHead()));
            var audioElement = new List<byte>();
            audioElement.AddRange(Element(SamplingFrequencyId, Float64(_audioSampleRate)));
            audioElement.AddRange(Element(ChannelsId, UInt((uint)_audioChannels)));
            audio.AddRange(Element(AudioId, [.. audioElement]));
            tracks.AddRange(Element(TrackEntryId, [.. audio]));
        }

        return Element(TracksId, [.. tracks]);
    }

    private byte[] BuildClusters()
    {
        var clusters = new List<byte>();
        var current = new List<Frame>();
        var clusterStart = 0;

        void Flush()
        {
            if (current.Count == 0)
            {
                return;
            }

            var content = new List<byte>();
            content.AddRange(Element(ClusterTimecodeId, UInt((uint)clusterStart)));
            foreach (var frame in current)
            {
                content.AddRange(SimpleBlock(frame, clusterStart));
            }

            clusters.AddRange(Element(ClusterId, [.. content]));
            current.Clear();
        }

        // Кадры и звуковые пакеты идут в контейнере по времени: дорожки
        // переплетаются, иначе звук оказывается позже видео.
        foreach (var frame in _frames.OrderBy(frame => frame.TimestampMs))
        {
            // Новый кластер начинается с опорного кадра видео и не растёт
            // дальше предела смещения блока (16 бит).
            var startsCluster = frame.Track == 1 && frame.IsKeyFrame;
            var tooFar = current.Count > 0 && frame.TimestampMs - clusterStart > MaxClusterSpanMs;

            if (current.Count > 0 && (startsCluster || tooFar))
            {
                Flush();
            }

            if (current.Count == 0)
            {
                clusterStart = frame.TimestampMs;
            }

            current.Add(frame);
        }

        Flush();

        return [.. clusters];
    }

    private static byte[] SimpleBlock(Frame frame, int clusterStart)
    {
        var content = new List<byte>();
        content.AddRange(EncodeSize(frame.Track));  // номер дорожки — VINT
        var relative = Math.Clamp(frame.TimestampMs - clusterStart, 0, ushort.MaxValue);
        content.AddRange(UInt16Be((ushort)relative));
        content.Add(frame.IsKeyFrame ? (byte)0x80 : (byte)0x00);
        content.AddRange(frame.Data);
        return Element(SimpleBlockId, [.. content]);
    }

    /// <summary>Заголовок OpusHead: кодек Opus с параметрами канала.</summary>
    private byte[] OpusHead()
    {
        var head = new List<byte>();
        head.AddRange("OpusHead"u8.ToArray());
        head.Add(1);                                          // версия
        head.Add((byte)_audioChannels);                       // число каналов
        head.AddRange(UInt16Le(312));                       // предсказание
        head.AddRange(UInt32Le((uint)_audioSampleRate));
        head.AddRange(UInt16Le(0));                         // усиление
        head.Add(0);                                          // семейство отображения каналов
        return [.. head];
    }

    private static byte[] Element(int id, byte[] payload)
    {
        var idBytes = EncodeId(id);
        var sizeBytes = EncodeSize(payload.Length);
        var result = new byte[idBytes.Length + sizeBytes.Length + payload.Length];
        idBytes.CopyTo(result, 0);
        sizeBytes.CopyTo(result, idBytes.Length);
        payload.CopyTo(result, idBytes.Length + sizeBytes.Length);
        return result;
    }

    private static byte[] EncodeId(int id)
    {
        var value = (uint)id;
        var length = 4;
        while (length > 1 && (value >> ((length - 1) * 8)) == 0)
        {
            length--;
        }

        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[length - 1 - i] = (byte)((value >> (i * 8)) & 0xFF);
        }

        return bytes;
    }

    /// <summary>Размер элемента EBML: переменная длина VINT.</summary>
    private static byte[] EncodeSize(long size)
    {
        var length = 1;
        while (length < 8 && size >= (1L << (7 * length)) - 1)
        {
            length++;
        }

        var bytes = new byte[length];
        var value = size;
        for (var i = length - 1; i >= 0; i--)
        {
            bytes[i] = (byte)(value & 0xFF);
            value >>= 8;
        }

        bytes[0] |= (byte)(0x80 >> (length - 1));
        return bytes;
    }

    private static byte[] UInt(long value)
    {
        if (value == 0)
        {
            return [0];
        }

        var bytes = new List<byte>();
        var v = value;
        while (v > 0)
        {
            bytes.Insert(0, (byte)(v & 0xFF));
            v >>= 8;
        }

        return [.. bytes];
    }

    private static byte[] UInt16Be(ushort value) => [(byte)(value >> 8), (byte)value];

    private static byte[] UInt16Le(ushort value) => [(byte)value, (byte)(value >> 8)];

    private static byte[] UInt32Le(uint value)
        => [(byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)];

    private static byte[] Float64(double value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(bytes, value);
        return bytes;
    }

    private sealed record Frame(int Track, int TimestampMs, bool IsKeyFrame, byte[] Data);
}
