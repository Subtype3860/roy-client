using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Разбор контейнера WebM в кадры (§5.8, PL-01, PL-02): дорожки, временные метки,
/// опорные кадры и дочитывание неполного файла, когда докачиваются куски по P2P.
/// </summary>
public sealed class WebmDemuxerTests
{
    [Fact]
    public void Дорожки_и_кадры_читаются_из_файла()
    {
        var file = BuildFile();

        var demuxer = new WebmDemuxer();
        Assert.True(demuxer.TryStart(file));
        demuxer.Append(file);

        var timeline = demuxer.Build();

        Assert.NotNull(timeline.VideoTrack);
        Assert.Equal("vp9", timeline.VideoTrack!.Codec);
        Assert.Equal(640, timeline.VideoTrack.Width);
        Assert.Equal(360, timeline.VideoTrack.Height);

        Assert.NotNull(timeline.AudioTrack);
        Assert.Equal("opus", timeline.AudioTrack!.Codec);
        Assert.Equal(48_000, timeline.AudioTrack.SampleRate);
        Assert.Equal(2, timeline.AudioTrack.Channels);

        var video = timeline.FramesOf(timeline.VideoTrack.Number);
        Assert.Equal(3, video.Count);
        Assert.Equal(0, video[0].TimeMs);
        Assert.Equal(1000, video[1].TimeMs);
        Assert.Equal(2000, video[2].TimeMs);
        Assert.True(video[0].IsKeyFrame);
        Assert.True(video[1].IsKeyFrame);
        Assert.False(video[2].IsKeyFrame);

        // Данные кадра лежат в файле по указанному смещению.
        Assert.Equal(3, video[0].Length);
        Assert.Equal((byte)0xAA, file[video[0].Offset]);
    }

    [Fact]
    public void Неполный_файл_разбирается_до_целого_кластера()
    {
        var file = BuildFile();
        var truncated = file[..(SecondClusterOffset(file) + 3)];

        var demuxer = new WebmDemuxer();
        Assert.True(demuxer.TryStart(truncated));
        demuxer.Append(truncated);

        var timeline = demuxer.Build();

        // Разбор не падает и отдаёт только те кадры, что целиком лежат в файле.
        Assert.NotEmpty(timeline.Frames);
        Assert.True(timeline.Frames.Count < 5);
    }

    [Fact]
    public void Докачанные_куски_дочитываются()
    {
        var file = BuildFile();
        var truncated = file[..(SecondClusterOffset(file) + 3)];

        var demuxer = new WebmDemuxer();
        Assert.True(demuxer.TryStart(truncated));
        demuxer.Append(truncated);
        var before = demuxer.Build().Frames.Count;

        demuxer.Append(file);
        var after = demuxer.Build().Frames.Count;

        Assert.True(after > before);
        Assert.Equal(5, after);
    }

    [Fact]
    public void Файл_не_WebM_не_разбирается()
    {
        var demuxer = new WebmDemuxer();
        Assert.False(demuxer.TryStart(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
    }

    /// <summary>Файл WebM: видеодорожка VP9, аудиодорожка Opus, три кадра и два пакета.</summary>
    private static byte[] BuildFile()
    {
        var writer = new WebmWriter(640, 360, frameRate: 30);
        writer.WriteVideoFrame([0xAA, 0xBB, 0xCC], 0, isKeyFrame: true);
        writer.WriteVideoFrame([0xDD], 1000, isKeyFrame: true);
        writer.WriteVideoFrame([0xEE, 0xFF], 2000, isKeyFrame: false);
        writer.WriteAudioPacket([0x11, 0x22], 0);
        writer.WriteAudioPacket([0x33], 20);
        return writer.ToArray();
    }

    /// <summary>Смещение второго кластера: первый кластер в файле один, второй — начало продолжения.</summary>
    private static int SecondClusterOffset(byte[] file)
    {
        ReadOnlySpan<byte> cluster = [0x1F, 0x43, 0xB6, 0x75];

        var first = file.AsSpan().IndexOf(cluster);
        Assert.True(first >= 0);

        var second = file.AsSpan(first + cluster.Length).IndexOf(cluster);
        Assert.True(second >= 0);

        return first + cluster.Length + second;
    }
}
