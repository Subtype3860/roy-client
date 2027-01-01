using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Приватные пути приложения для Windows, Linux и macOS (§5.6).
/// Корнем может быть переопределён переменная окружения ROY_DATA_ROOT — это нужно для
/// portable-запуска, тестов и развёртываний, где каталог данных ОС недоступен для записи.
///
/// Каталог данных ОС — основной. Если запись в него запрещена (защита папок, антивирус,
/// read-only профиль), приложение не падает: выбирается следующий доступный корень —
/// каталог рядом с исполняемым файлом или профиль пользователя. Выбранный корень
/// показывается в строке состояния: в новом каталоге приложение заводит новую личность,
/// поэтому прежние данные остаются в старом.
/// </summary>
public sealed class DesktopAppPaths : IAppPaths
{
    public const string RootOverrideVariable = "ROY_DATA_ROOT";

    private const string ProbeFileName = ".write-probe";

    public DesktopAppPaths(string applicationName = "Roy")
        : this(applicationName, ResolveRoots())
    {
    }

    /// <summary>
    /// Корни данных по порядку: первый — основной, остальные — запасные.
    /// </summary>
    public DesktopAppPaths(string applicationName, IReadOnlyList<string> candidateRoots)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        ArgumentNullException.ThrowIfNull(candidateRoots);

        if (candidateRoots.Count == 0)
        {
            throw new ArgumentException("Список корней данных пуст.", nameof(candidateRoots));
        }

        var failures = new List<string>();

        for (var index = 0; index < candidateRoots.Count; index++)
        {
            var root = Path.Combine(candidateRoots[index], applicationName);
            var data = Path.Combine(root, "data");
            var cache = Path.Combine(root, "cache");

            if (!TryPrepare(data, cache, out var reason))
            {
                failures.Add($"{candidateRoots[index]}: {reason}");
                continue;
            }

            RootDirectory = root;
            DataDirectory = data;
            CacheDirectory = cache;
            DatabasePath = Path.Combine(data, "roy.db");
            UsedFallback = index > 0;
            FallbackReason = index > 0 ? string.Join("; ", failures) : null;
            return;
        }

        throw new InvalidOperationException(
            "Не удалось подготовить каталог данных. Проверены: " + string.Join("; ", failures));
    }

    /// <summary>Корень приватных данных: внутри него лежат каталоги data и cache.</summary>
    public string RootDirectory { get; }

    public string DataDirectory { get; }

    public string CacheDirectory { get; }

    public string DatabasePath { get; }

    /// <summary>True, если выбран не основной каталог данных ОС, а запасной.</summary>
    public bool UsedFallback { get; }

    /// <summary>Причина перехода на запасной каталог; null, если основной каталог доступен.</summary>
    public string? FallbackReason { get; }

    /// <summary>
    /// Готовит каталоги и проверяет запись файлом: каталог может создаться, а запись в него — нет.
    /// </summary>
    private static bool TryPrepare(string dataDirectory, string cacheDirectory, out string reason)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            Directory.CreateDirectory(cacheDirectory);

            var probe = Path.Combine(dataDirectory, ProbeFileName);
            File.WriteAllText(probe, "ok");
            File.Delete(probe);

            reason = "каталог доступен";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or NotSupportedException or ArgumentException)
        {
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Корни по умолчанию: каталог данных ОС, затем каталог рядом с исполняемым файлом,
    /// затем профиль пользователя. Явный ROY_DATA_ROOT уважается буквально и без запасных вариантов.
    /// </summary>
    private static IReadOnlyList<string> ResolveRoots()
    {
        var overrideRoot = Environment.GetEnvironmentVariable(RootOverrideVariable);

        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            return new[] { overrideRoot };
        }

        var roots = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            roots.Add(localAppData);
        }

        var baseDirectory = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            roots.Add(baseDirectory);
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            roots.Add(profile);
        }

        return roots;
    }
}
