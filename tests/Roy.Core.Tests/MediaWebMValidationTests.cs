using System.Text;
using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Структурная проверка видео (§5.8): контейнер WebM, кодеки белого списка, длительность,
/// дорожки и запрещённые элементы. Файлы собираются синтетически, без внешних ресурсов.
/// </summary>
public sealed class MediaWebMValidationTests
{
    [Fact]
    public void Корректный_WebM_VP9_принимается()
    {
        var file = BuildWebM("V_VP9", audioCodec: null, durationSeconds: 12.5, chapters: false, subtitles: false);

        var result = MediaValidator.ValidateVideo(file);

        Assert.True(result.Accepted, result.Error);
        Assert.Equal(1920, result.Width);
        Assert.Equal(1080, result.Height);
        Assert.Equal(12_500, result.DurationMs);
        Assert.Equal(MediaCodecs.VideoVp9, result.VideoCodec);
    }

    [Fact]
    public void WebM_VP9_с_Opus_принимается()
    {
        var file = BuildWebM("V_VP9", audioCodec: "A_OPUS", durationSeconds: 3);

        var result = MediaValidator.ValidateVideo(file);

        Assert.True(result.Accepted, result.Error);
        Assert.Equal(MediaCodecs.AudioOpus, result.AudioCodec);
    }

    [Fact]
    public void AV1_отклоняется_до_подтверждения_на_P0_ОС()
    {
        var file = BuildWebM("V_AV1", audioCodec: null, durationSeconds: 5);

        var result = MediaValidator.ValidateVideo(file);

        Assert.False(result.Accepted);
        Assert.Contains("VP9", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Субтитры_и_главы_отклоняются()
    {
        var withSubtitles = BuildWebM("V_VP9", audioCodec: null, durationSeconds: 5, subtitles: true);
        var withChapters = BuildWebM("V_VP9", audioCodec: null, durationSeconds: 5, chapters: true);

        Assert.Contains("Субтитры", MediaValidator.ValidateVideo(withSubtitles).Error!, StringComparison.Ordinal);
        Assert.Contains("Главы", MediaValidator.ValidateVideo(withChapters).Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Слишком_длинное_видео_отклоняется()
    {
        var file = BuildWebM("V_VP9", audioCodec: null, durationSeconds: 200);

        var result = MediaValidator.ValidateVideo(file);

        Assert.False(result.Accepted);
        Assert.Contains("180", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Файл_не_WebM_отклоняется()
    {
        var result = MediaValidator.ValidateVideo(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

        Assert.False(result.Accepted);
        Assert.Contains("WebM", result.Error!, StringComparison.Ordinal);
    }

    /// <summary>Сборка синтетического WebM: EBML-заголовок, Segment, Info и Tracks.</summary>
    private static byte[] BuildWebM(
        string videoCodec,
        string? audioCodec,
        double durationSeconds,
        bool chapters = false,
        bool subtitles = false)
    {
        var ebmlHeader = TestEbml.Element(0x1A45DFA3, TestEbml.String(0x4282, "webm"));

        var info = TestEbml.Element(0x1549A966, TestEbml.Join(
            TestEbml.Uint(0x2AD7B1, 1_000_000),
            TestEbml.Float(0x4489, durationSeconds * 1000)));

        var videoTrack = TestEbml.Element(0xAE, TestEbml.Join(
            TestEbml.Uint(0xD7, 1),
            TestEbml.Uint(0x73C5, 1),
            TestEbml.Uint(0x83, 1),
            TestEbml.String(0x86, videoCodec),
            TestEbml.Element(0xE0, TestEbml.Join(
                TestEbml.Uint(0xB0, 1920),
                TestEbml.Uint(0xBA, 1080)))));

        var tracks = new List<byte[]> { videoTrack };

        if (audioCodec is not null)
        {
            tracks.Add(TestEbml.Element(0xAE, TestEbml.Join(
                TestEbml.Uint(0xD7, 2),
                TestEbml.Uint(0x83, 2),
                TestEbml.String(0x86, audioCodec))));
        }

        if (subtitles)
        {
            tracks.Add(TestEbml.Element(0xAE, TestEbml.Join(
                TestEbml.Uint(0xD7, 3),
                TestEbml.Uint(0x83, 17),
                TestEbml.String(0x86, "S_TEXT/UTF8"))));
        }

        var segmentPayload = new List<byte[]> { info, TestEbml.Element(0x1654AE6B, TestEbml.Join(tracks.ToArray())) };

        if (chapters)
        {
            segmentPayload.Add(TestEbml.Element(0x1043A770, TestEbml.Uint(0x45B9, 1)));
        }

        var segment = TestEbml.Element(0x18538067, TestEbml.Join(segmentPayload.ToArray()));
        return TestEbml.Join(ebmlHeader, segment);
    }
}

/// <summary>Сборка EBML-элементов для тестов контейнера WebM.</summary>
internal static class TestEbml
{
    public static byte[] Join(params byte[][] parts)
    {
        var result = new List<byte>();
        foreach (var part in parts)
        {
            result.AddRange(part);
        }

        return result.ToArray();
    }

    public static byte[] Element(int id, byte[] payload)
    {
        var idBytes = EncodeId(id);
        var sizeBytes = EncodeSize(payload.Length);
        return Join(idBytes, sizeBytes, payload);
    }

    public static byte[] Uint(int id, ulong value)
    {
        var bytes = new List<byte>();
        var remaining = value;
        do
        {
            bytes.Insert(0, (byte)(remaining & 0xFF));
            remaining >>= 8;
        }
        while (remaining > 0);

        return Element(id, bytes.ToArray());
    }

    public static byte[] String(int id, string value) => Element(id, Encoding.UTF8.GetBytes(value));

    public static byte[] Float(int id, double value)
    {
        var bytes = BitConverter.GetBytes((float)value);
        if (!BitConverter.IsLittleEndian)
        {
            Array.Reverse(bytes);
        }

        return Element(id, bytes);
    }

    private static byte[] EncodeId(int id)
    {
        if (id <= 0xFF)
        {
            return [(byte)id];
        }

        if (id <= 0xFFFF)
        {
            return [(byte)(id >> 8), (byte)id];
        }

        if (id <= 0xFFFFFF)
        {
            return [(byte)(id >> 16), (byte)(id >> 8), (byte)id];
        }

        return [(byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id];
    }

    private static byte[] EncodeSize(int size)
    {
        if (size < 0x7F)
        {
            return [(byte)(size | 0x80)];
        }

        if (size < 0x3FFF)
        {
            return [(byte)((size >> 8) | 0x40), (byte)size];
        }

        if (size < 0x1FFFFF)
        {
            return [(byte)((size >> 16) | 0x20), (byte)(size >> 8), (byte)size];
        }

        return [(byte)((size >> 24) | 0x10), (byte)(size >> 16), (byte)(size >> 8), (byte)size];
    }
}
