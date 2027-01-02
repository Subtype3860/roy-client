using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Roy.Ui.ViewModels;
using Roy.Ui.Views;

namespace Roy.Ui;

public partial class App : Avalonia.Application
{
    /// <summary>
    /// Точка сборки зависимостей задаётся платформенной головой (§10.5): UI не знает
    /// ни о LiteDB, ни о libsodium — только об абстракциях прикладного слоя.
    /// </summary>
    public static Func<MainWindowViewModel>? ViewModelFactory { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = CreateViewModel();
            desktop.MainWindow = new MainWindow { DataContext = viewModel };
            _ = viewModel.InitializeAsync();

            // Снимок окна: демонстрация экранов без вмешательства мыши (§9.2).
            if (!string.IsNullOrWhiteSpace(StartupOptions.ScreenshotPath))
            {
                _ = CaptureScreenshotAsync(desktop.MainWindow);
            }
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            // Телефон: окна нет, приложение показывает один экран (§9.6).
            var viewModel = CreateViewModel();
            single.MainView = new MainView { DataContext = viewModel };
            _ = viewModel.InitializeAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Модель представления от платформенной головы. Без неё приложение не
    /// запускается; проверки интерфейса поднимают Avalonia без жизненного цикла
    /// и фабрика им не нужна.
    /// </summary>
    private MainWindowViewModel CreateViewModel()
    {
        if (ViewModelFactory is null)
        {
            throw new InvalidOperationException(
                "Точка сборки зависимостей не задана: платформенная голова должна установить App.ViewModelFactory.");
        }

        return ViewModelFactory();
    }

    /// <summary>Снимает окно приложения в PNG-файл через движок Avalonia.</summary>
    private static async Task CaptureScreenshotAsync(Visual host)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, StartupOptions.ScreenshotDelaySeconds))).ConfigureAwait(true);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Снимается содержимое: окно на ПК и экран на телефоне.
                var visual = host switch
                {
                    Window window => window.Content as Visual,
                    ContentControl control => control.Content as Visual,
                    _ => host,
                };

                if (visual is null)
                {
                    return;
                }

                var width = (int)Math.Max(1, visual.Bounds.Width);
                var height = (int)Math.Max(1, visual.Bounds.Height);
                var target = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));

                target.Render(visual);

                // Файл появляется только целиком: иначе проверяющий процесс может
                // прочитать недописанный PNG и принять его за пустой снимок.
                var path = StartupOptions.ScreenshotPath!;
                var temp = path + ".tmp";

                target.Save(temp, new PngBitmapEncoderOptions());
                File.Move(temp, path, overwrite: true);
            }).GetTask().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // Снимок не удался — приложение продолжает работу, причина рядом с файлом.
            try
            {
                await File.WriteAllTextAsync(
                    StartupOptions.ScreenshotPath! + ".error.txt",
                    ex.ToString()).ConfigureAwait(true);
            }
            catch (Exception)
            {
            }
        }
    }
}