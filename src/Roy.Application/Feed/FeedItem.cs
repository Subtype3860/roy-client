using Roy.Core.Media;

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
    int CommentCount,
    IReadOnlyList<MediaAttachment>? Media = null,
    bool AllowComments = true)
{
    public string TimeLabel => CreatedAt.ToLocalTime().ToString("d MMM yyyy, HH:mm");

    /// <summary>Вложения поста: фото и видео (FE-02).</summary>
    public IReadOnlyList<MediaAttachment> Attachments { get; init; } = Media ?? [];

    /// <summary>Видеовложение: для него в ленте включается встроенный плеер (PL-01).</summary>
    public MediaAttachment? Video => Attachments.FirstOrDefault(item =>
        string.Equals(item.Kind, MediaKinds.Video, StringComparison.Ordinal));
}