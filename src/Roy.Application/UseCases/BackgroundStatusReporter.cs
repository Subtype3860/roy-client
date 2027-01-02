using Roy.Application.Abstractions;
using Roy.Platform.Abstractions;

namespace Roy.Application.UseCases;

/// <summary>
/// Состояние фоновой работы в трее и в системных уведомлениях (ST-02, ST-03):
/// пользователь должен видеть, что приложение раздаёт, что ждёт сеть или зарядку
/// и что оно готово принимать звонки в фоне. Ложных обещаний постоянной
/// доступности быть не должно, поэтому подсказка трея всегда отражает текущее
/// состояние, а уведомление приходит только при его смене.
/// </summary>
public sealed class BackgroundStatusReporter : IDisposable
{
    /// <summary>Как часто проверяется состояние передач и готовности к звонкам.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly MediaPolicyEngine _policy;
    private readonly BackgroundMode _background;
    private readonly ITrayIcon? _tray;
    private readonly ISystemNotifier? _notifier;
    private readonly CancellationTokenSource _cts = new();

    private Task? _loop;
    private string? _lastReason;
    private bool _reported;
    private bool _disposed;

    public BackgroundStatusReporter(
        MediaPolicyEngine policy,
        BackgroundMode background,
        ITrayIcon? tray = null,
        ISystemNotifier? notifier = null)
    {
        _policy = policy;
        _background = background;
        _tray = tray;
        _notifier = notifier;
    }

    /// <summary>Запускает периодическую проверку состояния фоновой работы.</summary>
    public void Start()
    {
        if (_loop is not null || _disposed)
        {
            return;
        }

        _loop = RunAsync(_cts.Token);
    }

    /// <summary>
    /// Одна проверка состояния: подсказка трея всегда актуальна, а уведомление
    /// приходит только при смене состояния — иначе пользователя засыпят повторы.
    /// </summary>
    public async Task UpdateAsync(CancellationToken cancellationToken = default)
    {
        // Фоновый режим выключен — трея нет, и состояние фоновой работы не показывается.
        if (!_background.IsEnabled)
        {
            return;
        }

        var reason = await _policy.GetTransferBlockReasonAsync(cancellationToken).ConfigureAwait(false);
        var report = await _policy.GetReportAsync(cancellationToken).ConfigureAwait(false);

        _tray?.Show(BuildTooltip(report, reason));

        if (_reported && _lastReason != reason)
        {
            _notifier?.Show(new SystemNotification(
                "Рой",
                reason ?? "Раздача возобновлена: файлы отдаются пирам.",
                SystemNotificationKind.Background));
        }

        _lastReason = reason;
        _reported = true;
    }

    /// <summary>Останавливает проверку состояния.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }

    /// <summary>Подсказка трея: что приложение делает прямо сейчас (ST-03).</summary>
    private static string BuildTooltip(StorageReport report, string? reason)
    {
        if (reason is not null)
        {
            return "Рой — " + Lower(reason);
        }

        var count = report.Entries.Count;

        return count > 0
            ? $"Рой — раздаёт файлов: {count}, готов принимать звонки в фоне"
            : "Рой — готов принимать звонки в фоне";
    }

    /// <summary>Первая буква строчная: подсказка продолжает фразу «Рой — …».</summary>
    private static string Lower(string text)
        => text.Length > 0 ? char.ToLowerInvariant(text[0]) + text[1..] : text;

    /// <summary>Цикл проверки состояния: сбой проверки не должен ронять приложение.</summary>
    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await UpdateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Трей и уведомления не настолько важны, чтобы из-за них падало приложение.
            }

            try
            {
                await Task.Delay(Interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
