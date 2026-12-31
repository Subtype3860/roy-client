using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Проверка записей сквозного прогона звонка между двумя экземплярами приложения:
/// обе стороны двустороннего звонка пишут свой файл WebM, и каждый должен быть
/// корректным WebM профиля VP9 + Opus (§5.8).
/// </summary>
public sealed class CallArtifactsTests
{
    [Theory]
    [InlineData("callee-stream.webm")]
    [InlineData("caller-stream.webm")]
    public void Запись_сквозного_прогона_проходит_валидатор(string fileName)
    {
        var root = RepositoryRoot();
        var path = Path.Combine(root, "docs", "artifacts", "call-p2p", fileName);
        if (!File.Exists(path))
        {
            Assert.Skip("Артефакт прогона отсутствует: прогоните build/call-p2p.ps1.");
        }

        var validation = MediaValidator.ValidateVideo(File.ReadAllBytes(path));

        Assert.True(validation.Accepted, validation.Error);
        Assert.Equal("vp9", validation.VideoCodec);
        Assert.Equal("opus", validation.AudioCodec);
        Assert.Equal(854, validation.Width);
        Assert.Equal(480, validation.Height);

        // Запись непустая: поток действительно принят.
        Assert.True(validation.DurationMs > 0);
    }

    /// <summary>Корневая папка решения: поднимаемся до файла Roy.slnx.</summary>
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Roy.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return AppContext.BaseDirectory;
    }
}
