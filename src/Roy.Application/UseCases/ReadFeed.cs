using System.Text.Json;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.Feed;
using Roy.Core.Channels;
using Roy.Core.Media;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>Сборка ленты из подписанных каналов (FE-01…FE-04).</summary>
public sealed class ReadFeed
{
    private readonly ILocalStore _store;

    public ReadFeed(ILocalStore store) => _store = store;

    /// <param name="channelFilter">Фильтр по каналу (CH-06); null — «Все».</param>
    public async Task<IReadOnlyList<FeedItem>> RunAsync(
        string? channelFilter = null,
        CancellationToken cancellationToken = default)
    {
        var channels = await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false);
        var blocks = await _store.LoadBlocksAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<FeedItem>();

        // Счётчики комментариев считаются один раз на канал (CM-01, FE-02).
        var commentCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var channelId in channels)
        {
            // Заблокированный канал скрывается из ленты (CH-08).
            if (BlockPolicy.IsBlocked(blocks, channelId))
            {
                continue;
            }

            foreach (var stored in await _store.LoadEventsAsync(channelId, cancellationToken).ConfigureAwait(false))
            {
                if (stored.Archived)
                {
                    continue;
                }

                if (stored.Event.Payload["type"]?.GetValue<string>() != EventTypes.PostComment)
                {
                    continue;
                }

                var postId = stored.Event.Payload["postId"]?.GetValue<string>();
                if (string.IsNullOrEmpty(postId))
                {
                    continue;
                }

                commentCounts[postId] = commentCounts.GetValueOrDefault(postId) + 1;
            }
        }

        foreach (var channelId in channels)
        {
            // Заблокированный канал скрывается из ленты (CH-08).
            if (BlockPolicy.IsBlocked(blocks, channelId))
            {
                continue;
            }

            if (channelFilter is not null
                && !string.Equals(channelFilter, channelId, StringComparison.Ordinal))
            {
                continue;
            }

            var manifest = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
            var channelName = manifest?.Name ?? channelId;

            foreach (var stored in await _store.LoadEventsAsync(channelId, cancellationToken).ConfigureAwait(false))
            {
                if (stored.Archived)
                {
                    continue;
                }

                if (stored.Event.Payload["type"]?.GetValue<string>() != EventTypes.PostCreate)
                {
                    continue;
                }

                var text = JsonRead.String(stored.Event.Payload, "text");
                var createdAt = DateTimeOffset.UnixEpoch;
                var createdAtText = JsonRead.String(stored.Event.Payload, "createdAt");
                if (!string.IsNullOrEmpty(createdAtText))
                {
                    Hashing.TryParseTimestamp(createdAtText, out createdAt);
                }

                var effective = FeedOrdering.EffectiveCreatedAt(createdAt, stored.ReceivedAt, out var suspicious);

                items.Add(new FeedItem(
                    stored.Event.Id,
                    channelId,
                    channelName,
                    JsonRead.String(stored.Event.Payload, "author"),
                    text,
                    createdAt,
                    effective,
                    suspicious,
                    CommentCount: commentCounts.GetValueOrDefault(stored.Event.Id),
                    Media: ReadAttachments(stored.Event.Payload),
                    AllowComments: CommentPolicy.AreAllowed(stored.Event.Payload)));
            }
        }

        return items
            .OrderByDescending(i => i.EffectiveCreatedAt)
            .ThenByDescending(i => i.EventId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Вложения поста из подписанного события: фото и видео. Разбор идёт
    /// до показа в ленте, чтобы встроенный плеер получил проверенное описание (FE-02).
    /// </summary>
    private static IReadOnlyList<MediaAttachment> ReadAttachments(JsonObject payload)
        => MediaAttachment.FromEvent(payload);
}