namespace Roy.Application.Feed;

/// <summary>Элемент ленты (§9.2, экран 01).</summary>
public sealed record FeedItem(
    string EventId,
    string ChannelId,
    string ChannelName,
    string AuthorFingerprint,
    string Text,
    DateTimeOffset CreatedAt,
    DateTimeOffset EffectiveCreatedAt,
    bool SuspiciousTime,
    int CommentCount)
{
    public string TimeLabel => CreatedAt.ToLocalTime().ToString("d MMM yyyy, HH:mm");
}