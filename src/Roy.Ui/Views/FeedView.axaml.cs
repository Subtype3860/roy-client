using Avalonia.Controls;
using Roy.Ui.ViewModels;

namespace Roy.Ui.Views;

public partial class FeedView : UserControl
{
    public FeedView()
    {
        InitializeComponent();

        // Подписка на прокрутку уже есть в разметке (ScrollChanged="OnFeedScrolled"):
        // вторая подписка звала бы догрузку страницы дважды на каждый шаг.
    }

    /// <summary>
    /// Догрузка страницы ленты у нижнего края списка (FE-06): посты приходят
    /// порциями, поэтому длинная лента не тормозит прокрутку (§10.1).
    /// </summary>
    private void OnFeedScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (DataContext is not FeedViewModel feed || !feed.HasMoreItems)
        {
            return;
        }

        // До конца списка осталось меньше двух экранов — пора брать следующую страницу.
        var remaining = FeedScroll.Extent.Height - FeedScroll.Viewport.Height - FeedScroll.Offset.Y;
        if (remaining <= FeedScroll.Viewport.Height * 2)
        {
            feed.LoadMoreCommand.Execute(null);
        }
    }
}