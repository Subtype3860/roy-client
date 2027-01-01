using BackgroundTasks;
using Roy.Platform.Abstractions;

namespace Roy.Ios;

/// <summary>
/// Фоновая работа на iOS (§4.3): только opportunistic-синхронизация через
/// BGTaskScheduler — когда запускать, решает система. Постоянного фонового
/// сервиса и фонового сидирования на iOS нет, это ограничение платформы.
/// </summary>
public sealed class IosBackgroundRunner : IBackgroundRunner
{
    /// <summary>Идентификатор фоновой задачи: он же в Info.plist.</summary>
    public const string TaskIdentifier = "net.roy.client.sync";

    public bool IsBackgroundSupported => true;

    /// <summary>Ставит задачу в очередь: система выполнит её, когда сочтёт нужным.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var request = new BGAppRefreshTaskRequest(TaskIdentifier);
            BGTaskScheduler.Shared.Submit(request, out _);
        }
        catch (Exception)
        {
            // Фоновая задача может быть отклонена системой: это не ошибка приложения.
        }

        return Task.CompletedTask;
    }

    /// <summary>Отменять задачу не нужно: система сама решит, когда её выполнить.</summary>
    public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Обработка фоновой задачи: работа должна быть короткой.</summary>
    public static void Handle(BGTask task)
    {
        if (task is not BGAppRefreshTask refresh)
        {
            task.SetTaskCompleted(false);
            return;
        }

        // Синхронизация в фоне выполняется получателем сегментов; здесь задача
        // просто завершается, чтобы система не считала её зависшей.
        refresh.SetTaskCompleted(true);
    }
}
