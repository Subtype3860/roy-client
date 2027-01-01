using Roy.Application.Abstractions;
using Roy.Core.Channels;

namespace Roy.Application.UseCases;

/// <summary>
/// Запуск сети libp2p и ретрансляция манифеста (AU-08, §8.2 шаги 0–2).
/// Узел подписывается на топики подписок, публикует собственный манифест и периодически
/// ретранслирует его, чтобы новый подписчик получил канал по инвайту.
/// </summary>
public sealed class NetworkBootstrap : IDisposable
{
    private readonly INetworkSyncTransport _network;
    private readonly ILocalStore _store;
    private readonly PublishManifest _publishManifest;
    private readonly SyncChannelEvents _sync;
    private Timer? _timer;

    public NetworkBootstrap(
        INetworkSyncTransport network,
        ILocalStore store,
        PublishManifest publishManifest,
        SyncChannelEvents sync)
    {
        _network = network;
        _store = store;
        _publishManifest = publishManifest;
        _sync = sync;
    }

    /// <summary>Периодичность ретрансляции манифеста и сводок.</summary>
    public TimeSpan RetransmitInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Запускает узел, подписывается на топики подписок и публикует манифест.</summary>
    public async Task<NetworkStatus> RunAsync(CancellationToken cancellationToken = default)
    {
        await _network.StartAsync(cancellationToken).ConfigureAwait(false);

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false))
        {
            _network.SubscribeChannel(channelId);
        }

        var published = await _publishManifest.RetransmitAsync(cancellationToken).ConfigureAwait(false);
        await _sync.PublishSummariesAsync(cancellationToken).ConfigureAwait(false);
        await _sync.PublishSegmentsAsync(cancellationToken).ConfigureAwait(false);

        return new NetworkStatus(_network.IsAvailable, _network.ListenAddress, _network.PeerId, published);
    }

    /// <summary>Периодическая ретрансляция манифеста и сводок в фоне.</summary>
    public void StartKeepAlive()
    {
        if (_timer is not null)
        {
            return;
        }

        _timer = new Timer(
            _ => _ = TickAsync(),
            null,
            RetransmitInterval,
            RetransmitInterval);
    }

    private async Task TickAsync()
    {
        try
        {
            if (!_network.IsAvailable)
            {
                return;
            }

            await _publishManifest.RetransmitAsync().ConfigureAwait(false);
            await _sync.PublishSummariesAsync().ConfigureAwait(false);
            await _sync.PublishSegmentsAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Фоновая ретрансляция не должна приводить к падению приложения.
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}

public sealed record NetworkStatus(bool Available, string ListenAddress, string PeerId, int ManifestsPublished);
