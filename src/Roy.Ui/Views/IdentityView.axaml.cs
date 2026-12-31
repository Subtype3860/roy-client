using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Roy.Ui.ViewModels;

namespace Roy.Ui.Views;

public partial class IdentityView : UserControl
{
    public IdentityView() => InitializeComponent();

    private async void OnCopyKeyPart(object? sender, RoutedEventArgs e)
        => await CopyAsync((sender as Button)?.DataContext as IdentityViewModel, vm => vm.ExportKeyPart);

    private async void OnCopySignaturePart(object? sender, RoutedEventArgs e)
        => await CopyAsync((sender as Button)?.DataContext as IdentityViewModel, vm => vm.ExportSignaturePart);

    private async System.Threading.Tasks.Task CopyAsync(IdentityViewModel? vm, Func<IdentityViewModel, string?> selector)
    {
        if (vm is null)
        {
            return;
        }

        var text = selector(vm);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text);
            vm.StatusMessage = "Скопировано в буфер обмена.";
        }
    }
}
