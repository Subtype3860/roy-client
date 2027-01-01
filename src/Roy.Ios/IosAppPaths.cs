using Roy.Platform.Abstractions;

namespace Roy.Ios;

/// <summary>
/// Приватные пути приложения на iOS (§5.6): песочница приложения, доступная
/// только самому приложению. Кэш вынесен в отдельный подкаталог, чтобы его
/// можно было очистить без потери личности и журнала.
/// </summary>
public sealed class IosAppPaths : IAppPaths
{
    public IosAppPaths()
    {
        var root = Path.Combine(ResolveRoot(), "roy");
        RootDirectory = root;
        DataDirectory = Path.Combine(root, "data");
        CacheDirectory = Path.Combine(root, "cache");
        DatabasePath = Path.Combine(DataDirectory, "roy.db");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(CacheDirectory);
    }

    public string RootDirectory { get; }

    public string DataDirectory { get; }

    public string CacheDirectory { get; }

    public string DatabasePath { get; }

    /// <summary>Песочница приложения: каталог Library из контейнера приложения.</summary>
    private static string ResolveRoot()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(local) ? AppContext.BaseDirectory : local;
    }
}
