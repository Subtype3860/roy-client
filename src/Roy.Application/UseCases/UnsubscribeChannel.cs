using Roy.Application.Abstractions;

namespace Roy.Application.UseCases;

/// <summary>Отписка от канала: канал скрывается из ленты, данные не удаляются (CH-08).</summary>
public sealed class UnsubscribeChannel
{
    private readonly ILocalStore _store;

    public UnsubscribeChannel(ILocalStore store) => _store = store;

    public Task RunAsync(string channelId, CancellationToken cancellationToken = default)
        => _store.UnsubscribeAsync(channelId, cancellationToken);
}
