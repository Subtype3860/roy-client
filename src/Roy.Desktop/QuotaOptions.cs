using Roy.Platform.Desktop;

namespace Roy.Desktop;

/// <summary>
/// Параметры живой проверки квоты хранилища (AC-05): лимит кэша, каталог данных
/// и путь отчёта. Проверка запускается без окна: тот же бинарник приложения.
/// </summary>
internal sealed record QuotaOptions(
    string DataDirectory,
    string ReportPath,
    long LimitBytes,
    int TimeoutMs,
    int EvictedWaitMs)
{
    /// <summary>Лимит кэша по умолчанию: 1 ГБ — приёмочный сценарий AC-05.</summary>
    public const long DefaultLimitBytes = 1024L * 1024 * 1024;

    /// <summary>Разбор параметров командной строки. Без --quota-check приложение запускается как обычно.</summary>
    public static QuotaOptions? TryParse(string[] args)
    {
        string? data = null;
        string? report = null;
        var limit = DefaultLimitBytes;
        var timeout = 600_000;
        var evictedWait = 20_000;

        foreach (var arg in args)
        {
            if (arg.StartsWith("--quota-data=", StringComparison.OrdinalIgnoreCase))
            {
                data = arg["--quota-data=".Length..];
            }
            else if (arg.StartsWith("--quota-report=", StringComparison.OrdinalIgnoreCase))
            {
                report = arg["--quota-report=".Length..];
            }
            else if (arg.StartsWith("--quota-limit=", StringComparison.OrdinalIgnoreCase)
                     && long.TryParse(arg["--quota-limit=".Length..], out var limitValue) && limitValue > 0)
            {
                limit = limitValue;
            }
            else if (arg.StartsWith("--quota-timeout=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--quota-timeout=".Length..], out var timeoutValue) && timeoutValue > 0)
            {
                timeout = timeoutValue;
            }
            else if (arg.StartsWith("--quota-evicted-wait=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(arg["--quota-evicted-wait=".Length..], out var waitValue) && waitValue > 0)
            {
                evictedWait = waitValue;
            }
        }

        if (!args.Any(arg => arg.StartsWith("--quota-check", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var paths = new DesktopAppPaths();

        return new QuotaOptions(
            data ?? Path.Combine(paths.DataDirectory, "quota-check"),
            report ?? Path.Combine(paths.DataDirectory, "quota-report.json"),
            limit,
            timeout,
            evictedWait);
    }
}
