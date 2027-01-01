using Roy.Core.Calls;
using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Матрица «кодек × платформа» (AC-23): базовый профиль публикации — VP9 и Opus,
/// AV1 выключен до подтверждения проверкой на всех P0-ОС. Публикация AV1
/// отклоняется с предложением VP9.
/// </summary>
public sealed class CodecMatrixTests
{
    [Fact]
    public void Матрица_содержит_все_целевые_платформы()
    {
        foreach (var platform in CodecMatrix.Platforms)
        {
            Assert.True(CodecMatrix.CanPublishOn(platform, MediaCodecs.VideoVp9), $"Нет VP9 для {platform}.");
            Assert.True(CodecMatrix.CanPublishOn(platform, MediaCodecs.AudioOpus), $"Нет Opus для {platform}.");
            Assert.True(CodecMatrix.CanPlaybackOn(platform, MediaCodecs.VideoVp9), $"Нет воспроизведения VP9 для {platform}.");
        }

        Assert.Equal(5, CodecMatrix.Platforms.Count);
        Assert.Equal(CodecMatrix.Platforms.Count * 3, CodecMatrix.Entries.Count);
    }

    [Fact]
    public void Базовый_профиль_публикуется_на_всех_платформах()
    {
        Assert.True(CodecMatrix.IsPublishable(MediaCodecs.VideoVp9));
        Assert.True(CodecMatrix.IsPublishable(MediaCodecs.AudioOpus));
    }

    [Fact]
    public void AV1_не_публикуется_до_подтверждения()
    {
        Assert.False(CodecMatrix.Av1Confirmed);
        Assert.Empty(CodecMatrix.Av1ConfirmedPlatforms);
        Assert.False(CodecMatrix.IsPublishable(MediaCodecs.VideoAv1));

        foreach (var platform in CodecMatrix.Platforms)
        {
            Assert.False(CodecMatrix.CanPublishOn(platform, MediaCodecs.VideoAv1), $"AV1 разрешён на {platform}.");
        }
    }

    [Fact]
    public void AV1_отклоняется_с_предложением_VP9()
    {
        var reason = CodecMatrix.RejectionReason(MediaCodecs.VideoAv1);

        Assert.NotNull(reason);
        Assert.Contains("VP9", reason!, StringComparison.Ordinal);
        Assert.Contains("AC-23", reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void Исходник_AV1_отклоняется_с_предложением_VP9()
    {
        var reason = CodecMatrix.SourceRejectionReason(MediaCodecs.VideoAv1);

        Assert.NotNull(reason);
        Assert.Contains("VP9", reason!, StringComparison.Ordinal);
        Assert.Contains("AC-23", reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void Кодек_вне_матрицы_не_публикуется()
    {
        Assert.False(CodecMatrix.IsPublishable("vp8"));
        Assert.False(CodecMatrix.IsPublishable("h264"));
        Assert.False(CodecMatrix.IsPublishable(null));
        Assert.False(CodecMatrix.IsPublishable(string.Empty));
    }

    [Fact]
    public void Валидатор_отклоняет_AV1_с_предложением_VP9()
    {
        var file = BuildWebM("V_AV1", audioCodec: null, durationSeconds: 5);

        var published = MediaValidator.ValidateVideo(file);
        Assert.False(published.Accepted);
        Assert.Contains("VP9", published.Error!, StringComparison.Ordinal);
        Assert.Contains("AC-23", published.Error!, StringComparison.Ordinal);

        var source = MediaValidator.ValidateVideoSource(file);
        Assert.False(source.Accepted);
        Assert.Contains("VP9", source.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Валидатор_принимает_VP9_после_проверки_матрицы()
    {
        var file = BuildWebM("V_VP9", audioCodec: "A_OPUS", durationSeconds: 5);

        var result = MediaValidator.ValidateVideo(file);

        Assert.True(result.Accepted, result.Error);
        Assert.Equal(MediaCodecs.VideoVp9, result.VideoCodec);
        Assert.Equal(MediaCodecs.AudioOpus, result.AudioCodec);
    }

    [Fact]
    public void Профиль_звонка_не_разрешает_AV1()
    {
        Assert.False(CallCodecPolicy.Av1Enabled);
        Assert.True(CallCodecPolicy.IsAllowedVideoCodec("VP9"));
        Assert.False(CallCodecPolicy.IsAllowedVideoCodec("AV1"));
        Assert.True(CallCodecPolicy.IsAllowedAudioCodec("OPUS"));
    }

    [Fact]
    public void Публикуемый_кодек_одинаков_на_всех_платформах()
    {
        foreach (var platform in CodecMatrix.Platforms)
        {
            Assert.True(CodecMatrix.CanPublishOn(platform, MediaCodecs.VideoVp9));
            Assert.True(CodecMatrix.CanPublishOn(platform, MediaCodecs.AudioOpus));
        }
    }

    /// <summary>Сборка синтетического WebM с заданным видеокодеком.</summary>
    private static byte[] BuildWebM(string videoCodec, string? audioCodec, double durationSeconds)
    {
        var ebmlHeader = TestEbml.Element(0x1A45DFA3, TestEbml.String(0x4282, "webm"));

        var info = TestEbml.Element(0x1549A966, TestEbml.Join(
            TestEbml.Uint(0x2AD7B1, 1_000_000),
            TestEbml.Float(0x4489, durationSeconds * 1000)));

        var videoTrack = TestEbml.Element(0xAE, TestEbml.Join(
            TestEbml.Uint(0x83, 1),
            TestEbml.String(0x86, videoCodec),
            TestEbml.Element(0xE0, TestEbml.Join(
                TestEbml.Uint(0xB0, 1920),
                TestEbml.Uint(0xBA, 1080)))));

        var tracks = new List<byte[]> { videoTrack };

        if (audioCodec is not null)
        {
            tracks.Add(TestEbml.Element(0xAE, TestEbml.Join(
                TestEbml.Uint(0x83, 2),
                TestEbml.String(0x86, audioCodec))));
        }

        var segment = TestEbml.Element(
            0x18538067,
            TestEbml.Join(info, TestEbml.Element(0x1654AE6B, TestEbml.Join(tracks.ToArray()))));

        return TestEbml.Join(ebmlHeader, segment);
    }
}
