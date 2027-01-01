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

                var text = stored.Event.Payload["text"]?.GetValue<string>() ?? string.Empty;
                var createdAt = Hashing.ParseTimestamp(stored.Event.Payload["createdAt"]?.GetValue<string>()
                    ?? "1970-01-01T00:00:00.000Z");

                var effective = FeedOrdering.EffectiveCreatedAt(createdAt, stored.ReceivedAt, out var suspicious);

                items.Add(new FeedItem(
                    stored.Event.Id,
                    channelId,
                    channelName,
                    stored.Event.Payload["author"]?.GetValue<string>() ?? string.Empty,
                    text,
                    createdAt,
                    effective,
                    suspicious,
                    CommentCount: commentCounts.GetValueOrDefault(stored.Event.Id),
                    Media: ReadAttachments(stored.Event.Payload)));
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
    {
        if (payload["media"] is not JsonArray array)
        {
            return [];
        }

        var attachments = new List<MediaAttachment>();
        foreach (var node in array)
        {
            if (node is not JsonObject item)
            {
                continue;
            }

            var attachment = MediaAttachment.FromJson(item);
            if (attachment is not null)
            {
                attachments.Add(attachment);
            }
        }

        return attachments;
    }
}