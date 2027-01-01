using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Protocols.Pubsub;
using Roy.Application.Abstractions;
using Roy.Core.Protocol;

namespace Roy.Infrastructure.Sync;

/// <summary>
/// Транспорт синхронизации на libp2p с gossipsub (§5.5, §8.2).
/// Узел подписывается на топики канала, публикует подписанные события, обменивается сводками
/// и запрашивает недостающие данные. Проверка подписи и роли выполняется получателем
/// (InboundEventPolicy): транспорт доверяет только формату сообщения.
/// </summary>
public sealed class LibP2pSyncTransport : INetworkSyncTransport, IAsyncDisposable
{
    /// <summary>Топик событий и манифестов канала.</summary>
    public const string TopicPrefix = "roy-channel-v1/";

    /// <summary>Топик сводок известных идентификаторов событий (§8.2, шаг 3).</summary>
    public const string SummaryTopicPrefix = "roy-summary-v1/";

    /// <summary>Топик запросов недостающих событий и родителей (§8.2, шаг 4).</summary>
    public const string RequestTopicPrefix = "roy-request-v1/";

    /// <summary>
    /// Топик раздачи медиа: предложения, запросы кусков и сами куски (§5.7, §8.5).
    /// PoC этапа 0: раздача идёт по libp2p; финальный канал — BitTorrent-рой (§4.2).
    /// </summary>
    public const string MediaTopicPrefix = "roy-media-v1/";

    private readonly ServiceProvider _provider;
    private readonly ILocalPeer _peer;
    private readonly PubsubRouter _router;
    private readonly IPeerStore _peerStore;
    private readonly ConcurrentDictionary<string, ITopic> _topics = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SyncMessage> _inbox = new();
    private readonly object _gate = new();
    private readonly List<string> _subscribedChannels = [];
    private readonly ConcurrentDictionary<string, Action<SyncMessage>> _messageHandlers = new(StringComparer.Ordinal);
    private readonly string _advertisedHost;

    public LibP2pSyncTransport(int listenPort = 0, string listenHost = "0.0.0.0", string? advertisedHost = null)
    {
        _provider = new ServiceCollection()
            .AddPubsub()
            .AddLibp2p(builder => builder.WithPubsub())
            .BuildServiceProvider();

        _peer = _provider.GetRequiredService<IPeerFactory>().Create();
        _router = _provider.GetRequiredService<PubsubRouter>();
        _peerStore = _provider.GetRequiredService<IPeerStore>();

        ListenPort = listenPort;
        ListenHost = listenHost;
        _advertisedHost = advertisedHost ?? listenHost;
    }

    /// <summary>Порт прослушивания; 0 — порт выбирается системой.</summary>
    public int ListenPort { get; private set; }

    /// <summary>Адрес прослушивания.</summary>
    public string ListenHost { get; }

    /// <summary>Идентификатор узла в сети libp2p.</summary>
    public string PeerId => _peer.Identity.PeerId.ToString();

    /// <summary>
    /// Точка входа для инвайта: адрес с идентификатором пира (§8.1). Инвайт самодостаточен,
    /// поэтому адрес должен быть доступен извне.
    /// </summary>
    public string ListenAddress => string.IsNullOrEmpty(PeerId)
        ? string.Empty
        : $"/ip4/{_advertisedHost}/tcp/{ListenPort}/p2p/{PeerId}";

    public bool IsAvailable { get; private set; }

    public string Description => $"libp2p gossipsub (peer {PeerId})";

    /// <summary>Запускает прослушивание и маршрутизатор gossip (§8.2, шаг 1).</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsAvailable)
        {
            return;
        }

        // Порт 0 выбирает система, но адрес нужен для инвайта: порт назначается заранее.
        var port = ListenPort == 0 ? FreePort() : ListenPort;
        var address = $"/ip4/{ListenHost}/tcp/{port}";
        await _peer.StartListenAsync(new[] { Multiaddress.Decode(address) }, cancellationToken).ConfigureAwait(false);
        await _router.StartAsync(_peer, cancellationToken).ConfigureAwait(false);

        ListenPort = _peer.ListenAddresses.Count > 0
            ? ExtractPort(_peer.ListenAddresses[0].ToString())
            : port;

        if (ListenPort == 0)
        {
            ListenPort = port;
        }

        IsAvailable = true;
    }

    /// <summary>Добавляет адрес пира: инвайт самодостаточен и несёт точки входа (§8.1).</summary>
    public void AddPeer(string multiaddress)
    {
        if (string.IsNullOrWhiteSpace(multiaddress))
        {
            return;
        }

        try
        {
            // Роутер сам дозвонится и согласует протокол gossip через peer store.
            _peerStore.Discover([Multiaddress.Decode(multiaddress)]);
        }
        catch (Exception)
        {
            // Некорректный адрес игнорируется: приложение не должно падать из-за ввода.
        }
    }

    /// <summary>Подписывается на топики канала: события, сводки и запросы (§8.2, шаг 2).</summary>
    public void SubscribeChannel(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return;
        }

        lock (_gate)
        {
            if (_subscribedChannels.Contains(channelId))
            {
                return;
            }

            foreach (var topicId in TopicIdsFor(channelId))
            {
                var topic = _router.GetTopic(topicId);
                topic.OnMessage += OnMessage;
                _topics[topicId] = topic;
            }

            _subscribedChannels.Add(channelId);
        }
    }

    /// <summary>Отписывается от топиков канала.</summary>
    public void UnsubscribeChannel(string channelId)
    {
        lock (_gate)
        {
            foreach (var topicId in TopicIdsFor(channelId))
            {
                if (_topics.TryRemove(topicId, out var topic))
                {
                    topic.OnMessage -= OnMessage;
                    topic.Unsubscribe();
                }
            }

            _subscribedChannels.Remove(channelId);
        }
    }

    /// <summary>
    /// Подписка на отдельный топик: личный диалог (§5.9). Топик известен обеим сторонам,
    /// поэтому конверты приходят без адресации конкретному пиру.
    /// </summary>
    public void SubscribeTopic(string topicId)
    {
        if (string.IsNullOrWhiteSpace(topicId))
        {
            return;
        }

        lock (_gate)
        {
            if (_topics.ContainsKey(topicId))
            {
                return;
            }

            var topic = _router.GetTopic(topicId);
            topic.OnMessage += OnMessage;
            _topics[topicId] = topic;
        }
    }

    /// <summary>Отписка от отдельного топика.</summary>
    public void UnsubscribeTopic(string topicId)
    {
        lock (_gate)
        {
            if (_topics.TryRemove(topicId, out var topic))
            {
                topic.OnMessage -= OnMessage;
                topic.Unsubscribe();
            }
        }
    }

    /// <summary>Каналы, на которые узел подписан.</summary>
    public IReadOnlyList<string> SubscribedChannels
    {
        get
        {
            lock (_gate)
            {
                return _subscribedChannels.ToArray();
            }
        }
    }

    public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default)
        => PublishMessageAsync(new SyncMessage(SyncMessageKinds.Event, evt.Channel, evt.ToJson()), cancellationToken);

    public async Task PublishMessageAsync(SyncMessage message, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrEmpty(message.Channel))
        {
            return;
        }

        var topicId = TopicIdFor(message.Kind, message.Channel);
        var topic = EnsureTopic(topicId);

        // Конверт: вид сообщения, канал и тело.
        var wire = new JsonObject
        {
            ["kind"] = message.Kind,
            ["channel"] = message.Channel,
            ["body"] = message.Payload.DeepClone(),
        };

        topic.Publish(Encoding.UTF8.GetBytes(CanonicalJson.SerializeToString(wire)));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SyncMessage>> ReceiveMessagesAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<SyncMessage>();

        while (_inbox.TryDequeue(out var message))
        {
            result.Add(message);
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return result;
    }

    /// <summary>Забирает только события — совместимость с базовым портом ISyncTransport.</summary>
    public async Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<SignedEvent>();

        foreach (var message in await ReceiveMessagesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!string.Equals(message.Kind, SyncMessageKinds.Event, StringComparison.Ordinal))
            {
                continue;
            }

            if (SignedEvent.TryFromWire(message.Payload, out var evt, out _) && evt is not null)
            {
                result.Add(evt);
            }
        }

        return result;
    }

    /// <summary>
    /// Подписка на сообщения по виду: сигналы звонка доставляются подписчику напрямую
    /// и не забираются потоком синхронизации.
    /// </summary>
    public IDisposable SubscribeMessages(string kind, Action<SyncMessage> handler)
    {
        if (string.IsNullOrWhiteSpace(kind) || handler is null)
        {
            return new Subscription(() => { });
        }

        _messageHandlers[kind] = handler;
        return new Subscription(() => _messageHandlers.TryRemove(kind, out _));
    }

    private Action<SyncMessage>? MessageHandlerFor(string kind)
        => _messageHandlers.TryGetValue(kind, out var handler) ? handler : null;

    private sealed class Subscription : IDisposable
    {
        private readonly Action _dispose;

        public Subscription(Action dispose) => _dispose = dispose;

        public void Dispose() => _dispose();
    }

    private ITopic EnsureTopic(string topicId)
    {
        if (_topics.TryGetValue(topicId, out var existing))
        {
            return existing;
        }

        var topic = _router.GetTopic(topicId);
        topic.OnMessage += OnMessage;
        _topics[topicId] = topic;
        return topic;
    }

    private void OnMessage(PeerId peerId, byte[] bytes)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(bytes);
        }
        catch (System.Text.Json.JsonException)
        {
            return;
        }

        if (node is not JsonObject obj)
        {
            return;
        }

        var kind = obj["kind"]?.GetValue<string>() ?? string.Empty;
        var channel = obj["channel"]?.GetValue<string>() ?? string.Empty;

        if (obj["body"] is not JsonObject body)
        {
            return;
        }

        // Отправитель известен транспорту: сигналы звонка проверяются по нему (CA-03).
        var message = new SyncMessage(kind, channel, body, peerId.ToString());

        // Подписчик на вид сообщения получает его сразу: такие сообщения не занимают
        // общую очередь синхронизации.
        var handler = MessageHandlerFor(kind);
        if (handler is not null)
        {
            try
            {
                handler(message);
            }
            catch (Exception)
            {
                // Ошибка подписчика не должна разрывать приём сообщений.
            }

            return;
        }

        _inbox.Enqueue(message);
    }

    private static IEnumerable<string> TopicIdsFor(string channelId)
    {
        yield return TopicPrefix + channelId;
        yield return SummaryTopicPrefix + channelId;
        yield return RequestTopicPrefix + channelId;
        yield return MediaTopicPrefix + channelId;
    }

    private static string TopicIdFor(string kind, string channelId)
        => kind switch
        {
            SyncMessageKinds.Summary => SummaryTopicPrefix + channelId,
            SyncMessageKinds.Request => RequestTopicPrefix + channelId,
            SyncMessageKinds.Media => MediaTopicPrefix + channelId,
            _ => TopicPrefix + channelId,
        };

    /// <summary>Свободный порт для прослушивания.</summary>
    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static int ExtractPort(string address)
    {
        var parts = address.Split('/');
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i] == "tcp" && int.TryParse(parts[i + 1], out var port))
            {
                return port;
            }
        }

        return 0;
    }

    public async ValueTask DisposeAsync()
    {
        IsAvailable = false;

        foreach (var topic in _topics.Values)
        {
            topic.OnMessage -= OnMessage;
        }

        _topics.Clear();

        try
        {
            await _peer.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Закрытие узла не должно приводить к падению приложения.
        }

        await _provider.DisposeAsync().ConfigureAwait(false);
    }
}
