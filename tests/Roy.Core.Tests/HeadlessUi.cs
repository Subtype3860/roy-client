using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Roy.Ui;

namespace Roy.Core.Tests;

/// <summary>
/// Запуск интерфейса без окна: проверки доступности строят экраны в headless-режиме,
/// поэтому проверка идёт по настоящей разметке, а не по исходному коду.
/// </summary>
internal static class HeadlessUi
{
    private static readonly object Gate = new();
    private static readonly ManualResetEventSlim Ready = new(false);
    private static bool _started;

    /// <summary>
    /// Поднимает Avalonia в headless-режиме в отдельном потоке: окна и раскладка
    /// живут только в нём, как в настоящем приложении.
    /// </summary>
    public static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_started)
            {
                return;
            }

            _started = true;

            var lifetime = new CancellationTokenSource();
            var thread = new Thread(() =>
            {
                AppBuilder.Configure<App>()
                    .UseHeadless(new AvaloniaHeadlessPlatformOptions())
                    .SetupWithoutStarting();

                Ready.Set();
                Dispatcher.UIThread.MainLoop(lifetime.Token);
            })
            {
                IsBackground = true,
                Name = "roy-ui-tests",
            };

            thread.Start();
            Ready.Wait();
        }
    }

    /// <summary>Выполняет действие в потоке интерфейса Avalonia.</summary>
    public static async Task<T> RunAsync<T>(Func<T> action)
    {
        EnsureStarted();
        return await Dispatcher.UIThread.InvokeAsync(action);
    }

    /// <summary>
    /// Показывает экран в окне заданного размера и прогоняет раскладку:
    /// размеры элементов после этого настоящие. Вызывается в потоке интерфейса.
    /// </summary>
    public static Window Show(Control view, int width, int height, double renderScaling = 1.0)
    {
        var window = new Window
        {
            Width = width,
            Height = height,
            Content = view,
        };

        window.Show();

        if (renderScaling != 1.0)
        {
            window.SetRenderScaling(renderScaling);
        }

        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
        return window;
    }
}
