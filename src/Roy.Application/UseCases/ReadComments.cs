using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Чтение комментариев к новости (CM-01): список с автором и временем.
/// Ответы автора канала помечаются бейджем «автор канала».
/// </summary>
public sealed class ReadComments
{
    private readonly ILocalStore _store;

    public ReadComments(ILocalStore store) => _store = store;

    public async Task<IReadOnlyList<CommentItem>> RunAsync(
        string channelId,
        string postId,
        CancellationToken cancellationToken = default)
    {
        var manifest = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
        var stored = await _store.LoadEventsAsync(channelId, cancellationToken).ConfigureAwait(false);

        var items = new List<CommentItem>();

        foreach (var item in stored)
        {
            var payload = item.Event.Payload;
            if (payload["type"]?.GetValue<string>() != EventTypes.PostComment)
            {
                continue;
            }

            if (payload["postId"]?.GetValue<string>() != postId)
            {
                continue;
            }

            var author = payload["author"]?.GetValue<string>() ?? string.Empty;
            var isChannelAuthor = manifest is not null
                && manifest.Authors.Any(a => string.Equals(a.Ed25519PublicKey, author, StringComparison.Ordinal));

            items.Add(new CommentItem(
                item.Event.Id,
                author,
                payload["text"]?.GetValue<string>() ?? string.Empty,
                Hashing.ParseTimestamp(payload["createdAt"]?.GetValue<string>() ?? "1970-01-01T00:00:00.000Z"),
                isChannelAuthor));
        }

        return items
            .OrderBy(i => i.CreatedAt)
            .ThenBy(i => i.EventId, StringComparer.Ordinal)
            .ToList();
    }
}

public sealed record CommentItem(
    string EventId,
    string AuthorFingerprint,
    string Text,
    DateTimeOffset CreatedAt,
    bool IsChannelAuthor);
