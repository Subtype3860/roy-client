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

                items.Add(BuildItem(
                    stored,
                    channelId,
                    channelName,
                    commentCounts.GetValueOrDefault(stored.Event.Id)));
            }
        }

        return items
            .OrderByDescending(i => i.EffectiveCreatedAt)
            .ThenByDescending(i => i.EventId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Страница ленты (FE-06): новости грузятся постранично, а счётчики
    /// комментариев считаются только для постов страницы — большой список
    /// не разбирается целиком.
    /// </summary>
    /// <param name="channelFilter">Фильтр по каналу (CH-06); null — «Все».</param>
    /// <param name="cursor">Положение ленты: сколько постов взято из каждого канала.</param>
    /// <param name="limit">Размер страницы.</param>
    public async Task<FeedPage> RunPageAsync(
        string? channelFilter = null,
        FeedCursor? cursor = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return new FeedPage([], FeedCursor.Empty);
        }

        var position = cursor ?? FeedCursor.Empty;

        // Работа с базой идёт вне потока интерфейса: выборка страницы не должна
        // блокировать кадр прокрутки (§10.1, FE-06).
        return await Task
            .Run(() => LoadPageAsync(channelFilter, position, limit, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Сборка страницы ленты: выборка постов и счётчики комментариев.</summary>
    private async Task<FeedPage> LoadPageAsync(
        string? channelFilter,
        FeedCursor position,
        int limit,
        CancellationToken cancellationToken)
    {
        var channels = await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false);
        var blocks = await _store.LoadBlocksAsync(cancellationToken).ConfigureAwait(false);
        var pages = new List<ChannelPage>();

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
            var taken = position.TakenFor(channelId);

            // Из базы берётся только нужная страница: база пропускает уже показанное.
            var posts = await _store
                .LoadPostEventsPageAsync(channelId, taken, limit, cancellationToken)
                .ConfigureAwait(false);

            var items = new List<FeedItem>(posts.Count);
            foreach (var stored in posts)
            {
                items.Add(BuildItem(stored, channelId, channelName, 0));
            }

            pages.Add(new ChannelPage(channelId, items));
        }

        // Слияние страниц каналов: в ленте пост из любого канала (FE-01).
        var merged = new List<(FeedItem Item, string ChannelId)>();

        // Головы страниц каналов: индекс следующего непрочитанного поста.
        var heads = new int[pages.Count];

        while (merged.Count < limit)
        {
            var best = -1;

            for (var index = 0; index < pages.Count; index++)
            {
                var head = heads[index];
                if (head >= pages[index].Items.Count)
                {
                    continue;
                }

                if (best < 0 || IsNewer(pages[index].Items[head], pages[best].Items[heads[best]]))
                {
                    best = index;
                }
            }

            if (best < 0)
            {
                break;
            }

            var item = pages[best].Items[heads[best]];
            merged.Add((item, pages[best].ChannelId));
            heads[best]++;
        }

        // Счётчики комментариев — только для постов страницы (CM-01, FE-02).
        var result = new List<FeedItem>(merged.Count);

        foreach (var (item, channelId) in merged)
        {
            var count = await _store
                .CountCommentsAsync(item.ChannelId, item.EventId, cancellationToken)
                .ConfigureAwait(false);

            result.Add(item with { CommentCount = count });
        }

        // Курсор: последний взятый пост каждого канала. Порядок выдачи базы
        // сохраняется, поэтому следующая страница начинается ровно за ним и
        // страницы не пересекаются (FE-06).
        var boundary = new Dictionary<string, FeedItem>(StringComparer.Ordinal);

        foreach (var (item, channelId) in merged)
        {
            boundary[channelId] = item;
        }

        var cursor = position;
        foreach (var (channelId, item) in boundary)
        {
            cursor = cursor.Advanced(channelId, new FeedPosition(item.CreatedAt, item.EventId));
        }

        return new FeedPage(result, cursor);
    }

    /// <summary>Пост новее: сначала по времени, потом по идентификатору (FE-01).</summary>
    private static bool IsNewer(FeedItem left, FeedItem right)
        => left.EffectiveCreatedAt > right.EffectiveCreatedAt
            || (left.EffectiveCreatedAt == right.EffectiveCreatedAt
                && string.CompareOrdinal(left.EventId, right.EventId) > 0);

    /// <summary>Страница одного канала внутри слияния (FE-01).</summary>
    private sealed record ChannelPage(string ChannelId, List<FeedItem> Items);

    /// <summary>Карточка новости для ленты (FE-01).</summary>
    private static FeedItem BuildItem(
        StoredEvent stored,
        string channelId,
        string channelName,
        int commentCount)
    {
        var payload = stored.Event.Payload;
        var text = JsonRead.String(payload, "text");
        var createdAt = DateTimeOffset.UnixEpoch;
        var createdAtText = JsonRead.String(payload, "createdAt");
        if (!string.IsNullOrEmpty(createdAtText))
        {
            Hashing.TryParseTimestamp(createdAtText, out createdAt);
        }

        var effective = FeedOrdering.EffectiveCreatedAt(createdAt, stored.ReceivedAt, out var suspicious);

        return new FeedItem(
            stored.Event.Id,
            channelId,
            channelName,
            JsonRead.String(payload, "author"),
            text,
            createdAt,
            effective,
            suspicious,
            CommentCount: commentCount,
            Media: ReadAttachments(payload),
            AllowComments: CommentPolicy.AreAllowed(payload));
    }

    /// <summary>
    /// Вложения поста из подписанного события: фото и видео. Разбор идёт
    /// до показа в ленте, чтобы встроенный плеер получил проверенное описание (FE-02).
    /// </summary>
    private static IReadOnlyList<MediaAttachment> ReadAttachments(JsonObject payload)
        => MediaAttachment.FromEvent(payload);
}