using Avalonia.Controls;
using Avalonia.Input;
using Roy.Ui.Controls;
using Roy.Ui.ViewModels;

namespace Roy.Ui.Views;

public partial class MediaEditorPanel : UserControl
{
    public MediaEditorPanel() => InitializeComponent();

    /// <summary>
    /// Esc в медиаредакторе (AC-19): сначала убирает подтверждение отмены,
    /// затем выходит из редактора.
    /// </summary>
    private void OnRootKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled)
        {
            return;
        }

        if (SheetEscape.HandleEscape(this, e))
        {
            return;
        }

        // Листа нет — выходим из редактора.
        if (DataContext is MediaEditorViewModel vm
            && vm.RequestCancelCommand is { } command
            && command.CanExecute(null))
        {
            command.Execute(null);
            e.Handled = true;
        }
    }
}
