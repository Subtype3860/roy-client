using Roy.Platform.Abstractions;

namespace Roy.Android;

/// <summary>
/// Приватные пути приложения на Android (§5.6): внутренний каталог приложения,
/// доступный только самому приложению. Кэш выносится в отдельный подкаталог,
/// чтобы его можно было очистить без потери личности и журнала.
/// </summary>
public sealed class AndroidAppPaths : IAppPaths
{
    public AndroidAppPaths()
    {
        var root = ResolveRoot();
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

    /// <summary>
    /// Внутренний каталог приложения. Если он недоступен, используется каталог
    /// внешнего хранилища приложений — это честнее, чем не запускаться вовсе.
    /// </summary>
    private static string ResolveRoot()
    {
        try
        {
            var files = Android.App.Application.Context.FilesDir?.AbsolutePath;
            if (!string.IsNullOrEmpty(files))
            {
                return Path.Combine(files, "roy");
            }
        }
        catch (Exception)
        {
            // Каталог недоступен: пробуем запасной путь.
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(string.IsNullOrEmpty(local) ? AppContext.BaseDirectory : local, "roy");
    }
}
