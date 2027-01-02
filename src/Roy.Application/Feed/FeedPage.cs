namespace Roy.Application.Feed;

/// <summary>
/// Положение поста в ленте: время события и его идентификатор.
/// Курсор страницы опирается на эту пару: следующая страница начинается с поста,
/// который идёт за указанным, поэтому страницы не пересекаются и не теряют
/// посты с одинаковым временем (FE-06).
/// </summary>
public sealed record FeedPosition(DateTimeOffset CreatedAt, string EventId);

/// <summary>
/// Положение ленты (FE-06): последний взятый пост по каждому каналу.
/// Курсор позволяет брать следующую страницу, не перечитывая ленту целиком.
/// </summary>
public sealed record FeedCursor(IReadOnlyDictionary<string, FeedPosition> Taken)
{
    /// <summary>Пустой курсор: лента ещё не загружена.</summary>
    public static FeedCursor Empty { get; } = new(new Dictionary<string, FeedPosition>(StringComparer.Ordinal));

    /// <summary>Положение по каналу; null — канал ещё не показан.</summary>
    public FeedPosition? TakenFor(string channelId) => Taken.GetValueOrDefault(channelId);

    /// <summary>Курсор со сдвигом: в канале взят ещё один пост.</summary>
    public FeedCursor Advanced(string channelId, FeedPosition position)
    {
        var next = new Dictionary<string, FeedPosition>(Taken, StringComparer.Ordinal)
        {
            [channelId] = position,
        };

        return new FeedCursor(next);
    }
}

/// <summary>Страница ленты: посты и новое положение (FE-06).</summary>
public sealed record FeedPage(IReadOnlyList<FeedItem> Items, FeedCursor Cursor);
