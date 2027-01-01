using Roy.Platform.Desktop;

namespace Roy.Core.Tests;

/// <summary>
/// Запасной каталог данных: клиент не падает, когда каталог данных ОС закрыт для записи (§5.6).
/// </summary>
public sealed class DesktopAppPathsTests
{
    [Fact]
    public void PrimaryRootIsUsedWhenItIsWritable()
    {
        var root = NewTempRoot();
        Directory.CreateDirectory(root);

        try
        {
            var paths = new DesktopAppPaths("RoyTest", [root]);

            Assert.False(paths.UsedFallback);
            Assert.Null(paths.FallbackReason);
            Assert.Equal(Path.Combine(root, "RoyTest"), paths.RootDirectory);
            Assert.True(Directory.Exists(paths.DataDirectory));
            Assert.True(Directory.Exists(paths.CacheDirectory));
            Assert.Equal(Path.Combine(paths.DataDirectory, "roy.db"), paths.DatabasePath);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void NextRootIsUsedWhenPrimaryRootIsNotWritable()
    {
        var blocked = NewTempRoot();
        var fallback = NewTempRoot();

        // На месте корня лежит файл: каталог с таким именем создать нельзя.
        File.WriteAllText(blocked, "x");
        Directory.CreateDirectory(fallback);

        try
        {
            var paths = new DesktopAppPaths("RoyTest", [blocked, fallback]);

            Assert.True(paths.UsedFallback);
            Assert.NotNull(paths.FallbackReason);
            Assert.Equal(Path.Combine(fallback, "RoyTest"), paths.RootDirectory);
            Assert.True(Directory.Exists(paths.DataDirectory));
        }
        finally
        {
            Cleanup(blocked);
            Cleanup(fallback);
        }
    }

    [Fact]
    public void StartupFailsWithClearMessageWhenNoRootIsWritable()
    {
        var blocked = NewTempRoot();
        File.WriteAllText(blocked, "x");

        try
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => new DesktopAppPaths("RoyTest", [blocked]));

            Assert.Contains("каталог данных", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(blocked);
        }
    }

    /// <summary>Уникальный путь корня рядом с тестовой сборкой: системный TEMP может быть закрыт.</summary>
    private static string NewTempRoot()
    {
        var baseDirectory = Path.Combine(AppContext.BaseDirectory, "paths-test");
        Directory.CreateDirectory(baseDirectory);

        return Path.Combine(baseDirectory, Guid.NewGuid().ToString("N"));
    }

    private static void Cleanup(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
