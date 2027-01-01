using Roy.Core.Media;
using Roy.Infrastructure.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Правка кадра при публикации видео (ME-01…ME-05, AC-21): поворот и кадрирование
/// применяются к исходнику до кодирования, поэтому в ленту попадает собранный кадр.
/// </summary>
public sealed class VideoFrameEditTests
{
    [Fact]
    public void Поворот_видео_на_90_даёт_вертикальный_кадр()
    {
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);

        using var pipeline = new WebmVideoPipeline();
        var result = pipeline.ConvertVideo(source, VideoEdit.None, new MediaEdit(90, 1.0, 0, 0, 1, 1));

        Assert.True(result.Converted, result.Error);
        Assert.Equal(90, result.Width);
        Assert.Equal(160, result.Height);
    }

    [Fact]
    public void Кадрирование_видео_уменьшает_кадр()
    {
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);

        using var pipeline = new WebmVideoPipeline();
        var result = pipeline.ConvertVideo(
            source,
            VideoEdit.None,
            new MediaEdit(0, 1.0, 0.25, 0.0, 0.75, 1.0));

        Assert.True(result.Converted, result.Error);
        Assert.Equal(80, result.Width);
        Assert.Equal(90, result.Height);
    }

    [Fact]
    public void Кадрирование_и_поворот_вместе_дают_и_тот_и_другой_кадр()
    {
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);

        using var pipeline = new WebmVideoPipeline();
        var result = pipeline.ConvertVideo(
            source,
            VideoEdit.None,
            new MediaEdit(90, 1.0, 0.0, 0.0, 0.5, 1.0));

        Assert.True(result.Converted, result.Error);
        Assert.Equal(90, result.Width);
        Assert.Equal(80, result.Height);
    }

    [Fact]
    public void Без_правки_кадр_видео_не_меняется()
    {
        var source = DemoVideoFactory.CreateSampleWebm(160, 90, 10);

        using var pipeline = new WebmVideoPipeline();
        var result = pipeline.ConvertVideo(source);

        Assert.True(result.Converted, result.Error);
        Assert.Equal(160, result.Width);
        Assert.Equal(90, result.Height);
    }
}
