using Avalonia.Controls;

namespace Roy.Ui.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;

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

    /// <summary>Пересчёт раскладки по ширине окна (§9.6): 600 dp и 1024 dp.</summary>
    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is ViewModels.MainWindowViewModel vm)
        {
            vm.ApplyLayout(e.NewSize.Width);
        }
    }
}
