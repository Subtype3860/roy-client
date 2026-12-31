using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Приватные пути приложения для Windows, Linux и macOS (§5.6).
/// Корнем может быть переопределён переменной окружения ROY_DATA_ROOT — это нужно для
/// portable-запуска, тестов и развёртываний, где каталог данных ОС недоступен для записи.
/// </summary>
public sealed class DesktopAppPaths : IAppPaths
{
    public const string RootOverrideVariable = "ROY_DATA_ROOT";

    public DesktopAppPaths(string applicationName = "Roy")
    {
        var overrideRoot = Environment.GetEnvironmentVariable(RootOverrideVariable);
        var root = string.IsNullOrWhiteSpace(overrideRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                applicationName)
            : Path.Combine(overrideRoot, applicationName);

        DataDirectory = Path.Combine(root, "data");
        CacheDirectory = Path.Combine(root, "cache");
        DatabasePath = Path.Combine(DataDirectory, "roy.db");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(CacheDirectory);
    }

    public string DataDirectory { get; }

    public string CacheDirectory { get; }

    public string DatabasePath { get; }
}