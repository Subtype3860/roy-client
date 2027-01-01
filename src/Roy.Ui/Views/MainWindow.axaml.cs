using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Roy.Ui.ViewModels;

namespace Roy.Ui.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
        DataContextChanged += OnDataContextChanged;

        // Размер окна по параметру запуска: демонстрация трёх раскладок (§9.6).
        if (StartupOptions.WindowWidth is { } width)
        {
            MinWidth = Math.Min(MinWidth, width);
            Width = width;
        }

        if (StartupOptions.WindowHeight is { } height)
        {
            MinHeight = Math.Min(MinHeight, height);
            Height = height;
        }
    }

    /// <summary>Пересчёт раскладки по ширине окна (§9.6).</summary>
    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.ApplyLayout(e.NewSize.Width);
        }
    }

    /// <summary>
    /// Закрытие окна: при включённом фоновом режиме приложение прячется в трей
    /// и продолжает принимать звонки, иначе закрытие завершает его (§4.3, CA-06).
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && vm.Background.TrayEnabled)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    /// <summary>Подписка на события трея: они приходят из потока трея.</summary>
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        vm.OpenWindowRequested += OnOpenWindowRequested;
        vm.ExitRequested += OnExitRequested;
    }

    /// <summary>Пользователь открыл приложение из трея: показываем окно.</summary>
    private void OnOpenWindowRequested()
    {
        Dispatcher.UIThread.Post(() =>
        {
            Show();

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            // Подъём поверх остальных окон: иначе приложение останется в трее.
            Topmost = true;
            Topmost = false;
            Activate();
        });
    }

    /// <summary>Пользователь попросил выйти из трея: завершаем приложение.</summary>
    private void OnExitRequested()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown();
            }
        });
    }
}
