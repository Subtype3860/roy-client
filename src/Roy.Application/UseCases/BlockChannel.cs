using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Блокировка канала, автора или пира (CH-08). Блокировка — единственное действие, гарантированно
/// прекращающее загрузку, сидирование и ретрансляцию событий.
/// </summary>
public sealed class BlockChannel
{
    private readonly ILocalStore _store;
    private readonly IClock _clock;

    public BlockChannel(ILocalStore store, IClock clock)
    {
        _store = store;
        _clock = clock;
    }

    /// <summary>Ставит блокировку. Повторная блокировка того же адреса не создаёт дубликат.</summary>
    public async Task<bool> RunAsync(string kind, string target, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var blocks = await _store.LoadBlocksAsync(cancellationToken).ConfigureAwait(false);
        if (blocks.Any(b => string.Equals(b.Kind, kind, StringComparison.Ordinal)
                            && string.Equals(b.Target, target, StringComparison.Ordinal)))
        {
            return false;
        }

        await _store.SaveBlockAsync(new ChannelBlock(kind, target, _clock.UtcNow), cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Снимает блокировку.</summary>
    public async Task<bool> RemoveAsync(string kind, string target, CancellationToken cancellationToken = default)
    {
        await _store.RemoveBlockAsync(kind, target, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Заблокирован ли канал или автор.</summary>
    public async Task<bool> IsBlockedAsync(string channelId, string? author = null, CancellationToken cancellationToken = default)
        => BlockPolicy.IsBlocked(await _store.LoadBlocksAsync(cancellationToken).ConfigureAwait(false), channelId, author);
}
