using Avalonia.Controls;

namespace Roy.Ui.Views;

/// <summary>
/// Корневое содержимое приложения (§9.6). Окно на ПК и экран на телефоне
/// показывают одно и то же содержимое: различается только оболочка.
/// </summary>
public partial class MainView : UserControl
{
    public MainView() => InitializeComponent();
}
