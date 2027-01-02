using Avalonia.Controls;
using Avalonia.Input;
using Roy.Ui.Controls;

namespace Roy.Ui.Views;

public partial class ComposeView : UserControl
{
    public ComposeView() => InitializeComponent();

    /// <summary>
    /// Esc закрывает верхний открытый лист (AC-19): подтверждение обрезки или
    /// медиаредактор. Обработчик висит на корне экрана, поэтому Esc работает и
    /// когда фокус остался под листом.
    /// </summary>
    private void OnRootKeyDown(object? sender, KeyEventArgs e) => SheetEscape.HandleEscape(this, e);
}
