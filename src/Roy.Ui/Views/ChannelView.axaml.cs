using Avalonia.Controls;
using Avalonia.Input;
using Roy.Ui.Controls;

namespace Roy.Ui.Views;

public sealed partial class ChannelView : UserControl
{
    public ChannelView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Esc закрывает лист блокировки канала (AC-19).
    /// </summary>
    private void OnRootKeyDown(object? sender, KeyEventArgs e) => SheetEscape.HandleEscape(this, e);
}
