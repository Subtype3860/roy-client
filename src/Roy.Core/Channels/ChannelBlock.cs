namespace Roy.Core.Channels;

public static class BlockKinds
{
    /// <summary>Блокировка канала целиком.</summary>
    public const string Channel = "channel";

    /// <summary>Блокировка автора во всех каналах.</summary>
    public const string Author = "author";

    /// <summary>Блокировка сетевого пира.</summary>
    public const string Peer = "peer";
}

/// <summary>Заблокированная цель (CH-08).</summary>
public sealed record ChannelBlock(string Kind, string Target, DateTimeOffset BlockedAt);

/// <summary>
/// Правила блокировки (CH-08): блокировка — единственное действие, гарантированно прекращающее
/// загрузку, сидирование и ретрансляцию событий канала или автора.
/// </summary>
public static class BlockPolicy
{
    /// <summary>Заблокирован ли канал или автор.</summary>
    public static bool IsBlocked(IReadOnlyList<ChannelBlock> blocks, string channelId, string? author = null)
    {
        foreach (var block in blocks)
        {
            if (string.Equals(block.Kind, BlockKinds.Channel, StringComparison.Ordinal)
                && string.Equals(block.Target, channelId, StringComparison.Ordinal))
            {
                return true;
            }

            if (author is not null
                && string.Equals(block.Kind, BlockKinds.Author, StringComparison.Ordinal)
                && string.Equals(block.Target, author, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Заблокирован ли пир.</summary>
    public static bool IsPeerBlocked(IReadOnlyList<ChannelBlock> blocks, string peerId)
        => blocks.Any(b => string.Equals(b.Kind, BlockKinds.Peer, StringComparison.Ordinal)
                           && string.Equals(b.Target, peerId, StringComparison.Ordinal));
}
