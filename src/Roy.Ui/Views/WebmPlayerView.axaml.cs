using Avalonia.Controls;
using Avalonia.Input;
using Roy.Ui.ViewModels;

namespace Roy.Ui.Views;

/// <summary>Встроенный плеер видео в ленте (§5.8, PL-01…PL-04).</summary>
public sealed partial class WebmPlayerView : UserControl
{
    public WebmPlayerView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Перемотка срабатывает в момент отпускания ползунка: пока его тянут,
    /// воспроизведение продолжается с прежнего места (PL-03).
    /// </summary>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if (e.Source is Slider && DataContext is WebmPlayerViewModel player)
        {
            player.IsSeeking = false;
            player.SeekCommand.Execute(player.SeekPosition);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (e.Source is Slider && DataContext is WebmPlayerViewModel player)
        {
            player.IsSeeking = true;
        }
    }
}
