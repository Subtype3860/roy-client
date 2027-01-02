using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Libp2p.Protocols.KadDht;
using Libp2p.Protocols.KadDht.Integration;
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
    private readonly ConcurrentDictionary<string, List<Action<SyncMessage>>> _messageHandlers = new(StringComparer.Ordinal);
    private readonly string _advertisedHost;
    private readonly List<Multiaddress> _knownPeers = [];
    private readonly object _dhtGate = new();
    private KadDhtProtocol? _dht;
    private Task? _dhtTask;
    private CancellationTokenSource? _dhtCts;
    private bool _dhtStarted;

    /// <summary>
    /// Предел ожидания операции DHT: сетевая ошибка не должна задерживать
    /// синхронизацию и блокировать её (§8.6).
    /// </summary>
    private static readonly TimeSpan DhtTimeout = TimeSpan.FromSeconds(3);

    public LibP2pSyncTransport(int listenPort = 0, string listenHost = "0.0.0.0", string? advertisedHost = null)
    {
        _provider = new ServiceCollection()
            .AddPubsub()
            .AddKadDht(options =>
            {
                // Сегмент журнала до 256 КБ (§5.11): значение DHT должно его вмещать.
                options.MaxValueSize = 320 * 1024;
                options.MaxMessageSize = 1024 * 1024;
            })
            .AddLibp2p(builder => builder.WithPubsub().WithKadDht())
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

    /// <summary>Статистика DHT — диагностика сети (§5.5).</summary>
    public string DhtStatistics => _dht is null
        ? "DHT недоступен"
        : string.Join(", ", _dht.GetStatistics().Select(pair => pair.Key + "=" + pair.Value));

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

    /// <summary>
    /// Публикует сегмент журнала в DHT по его идентификатору (§5.11):
    /// содержимое адресуется хешем, поэтому получатель сверяет его до разбора.
    /// </summary>
    public async Task PublishSegmentAsync(SegmentPointer pointer, byte[] content, CancellationToken cancellationToken = default)
    {
        if (!EnsureDhtStarted())
        {
            return;
        }

        var dht = _dht;
        if (dht is null)
        {
            return;
        }

        await RunDhtAsync(
            token => dht.PutValueAsync(
                Encoding.UTF8.GetBytes(SegmentPointer.SegmentKey(pointer.SegmentHash)),
                content,
                token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Публикует головы канала и указатели на актуальные сегменты в DHT
    /// (§5.11, §8.2, шаг 2): по ним пиры узнают, что докачивать.
    /// </summary>
    public async Task PublishChannelHeadsAsync(ChannelHeads heads, CancellationToken cancellationToken = default)
    {
        if (!EnsureDhtStarted())
        {
            return;
        }

        var dht = _dht;
        if (dht is null)
        {
            return;
        }

        await RunDhtAsync(
            token => dht.PutValueAsync(
                Encoding.UTF8.GetBytes(ChannelHeads.HeadsKey(heads.Channel)),
                heads.Encode(),
                token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Публикует манифест канала в DHT и регистрирует устройство провайдером манифеста
    /// (§8.2, шаг 0): значение лежит в хранилище DHT, а провайдер отвечает за актуальность.
    /// </summary>
    public async Task PublishManifestAsync(string channelId, byte[] content, CancellationToken cancellationToken = default)
    {
        if (!EnsureDhtStarted() || string.IsNullOrEmpty(channelId) || content.Length == 0)
        {
            return;
        }

        var dht = _dht;
        if (dht is null)
        {
            return;
        }

        var key = Encoding.UTF8.GetBytes(ChannelManifest.ManifestKey(channelId));

        await RunDhtAsync(
            token => dht.PutValueAsync(key, content, token),
            cancellationToken).ConfigureAwait(false);

        // Устройство становится провайдером манифеста: по этому ключу пиры находят,
        // у кого спросить манифест, без прямого контакта с автором (§8.2, шаг 0).
        await RunDhtAsync(
            token => dht.ProvideAsync(key, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ищет провайдеров манифеста канала в DHT (§8.2, шаг 0).</summary>
    public async Task<IReadOnlyList<string>> FindManifestProvidersAsync(
        string channelId,
        CancellationToken cancellationToken = default)
    {
        if (!EnsureDhtStarted() || string.IsNullOrEmpty(channelId))
        {
            return [];
        }

        var dht = _dht;
        if (dht is null)
        {
            return [];
        }

        var key = Encoding.UTF8.GetBytes(ChannelManifest.ManifestKey(channelId));

        try
        {
            var task = dht.FindProvidersAsync(key, 16, cancellationToken);
            var finished = await Task.WhenAny(task, Task.Delay(DhtTimeout, CancellationToken.None)).ConfigureAwait(false);

            if (finished != task)
            {
                return [];
            }

            var providers = await task.ConfigureAwait(false);
            if (providers is null)
            {
                return [];
            }

            var result = new List<string>();
            foreach (var provider in providers)
            {
                result.Add(provider.ToString());
            }

            return result;
        }
        catch (Exception)
        {
            // DHT недоступен: провайдеры ищутся по gossip, манифест придёт в топик.
            return [];
        }
    }

    /// <summary>Забирает подписанный манифест канала из DHT (§8.2, шаг 0).</summary>
    public async Task<byte[]?> DownloadManifestAsync(string channelId, CancellationToken cancellationToken = default)
    {
        if (!EnsureDhtStarted() || string.IsNullOrEmpty(channelId))
        {
            return null;
        }

        var dht = _dht;
        if (dht is null)
        {
            return null;
        }

        var value = await RunDhtValueAsync(
            token => dht.GetValueAsync(
                Encoding.UTF8.GetBytes(ChannelManifest.ManifestKey(channelId)),
                token),
            cancellationToken).ConfigureAwait(false);

        return value is { Length: > 0 } ? value : null;
    }

    /// <summary>Ищет указатели на сегменты журнала канала в DHT (§8.2, шаг 2).</summary>
    public async Task<IReadOnlyList<SegmentPointer>> FindSegmentPointersAsync(
        string channelId,
        CancellationToken cancellationToken = default)
    {
        if (!EnsureDhtStarted())
        {
            return [];
        }

        var dht = _dht;
        if (dht is null || string.IsNullOrEmpty(channelId))
        {
            return [];
        }

        var value = await RunDhtValueAsync(
            token => dht.GetValueAsync(
                Encoding.UTF8.GetBytes(ChannelHeads.HeadsKey(channelId)),
                token),
            cancellationToken).ConfigureAwait(false);

        if (value is null || value.Length == 0)
        {
            return [];
        }

        if (!ChannelHeads.TryDecode(value, out var heads, out _) || heads is null)
        {
            return [];
        }

        return heads.Segments;
    }

    /// <summary>Забирает содержимое сегмента журнала из DHT по его идентификатору (§5.11).</summary>
    public async Task<byte[]?> DownloadSegmentAsync(string hash, CancellationToken cancellationToken = default)
    {
        if (!EnsureDhtStarted())
        {
            return null;
        }

        var dht = _dht;
        if (dht is null || string.IsNullOrEmpty(hash))
        {
            return null;
        }

        var value = await RunDhtValueAsync(
            token => dht.GetValueAsync(
                Encoding.UTF8.GetBytes(SegmentPointer.SegmentKey(hash)),
                token),
            cancellationToken).ConfigureAwait(false);

        return value is { Length: > 0 } ? value : null;
    }

    /// <summary>
    /// Выполняет операцию DHT с пределом ожидания: недоступная сеть — обычная
    /// ситуация, а не повод задерживать синхронизацию (§8.6).
    /// </summary>
    private static async Task<bool> RunDhtAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
    {
        try
        {
            var task = operation(cancellationToken);
            var finished = await Task.WhenAny(task, Task.Delay(DhtTimeout, CancellationToken.None)).ConfigureAwait(false);

            if (finished != task)
            {
                return false;
            }

            await task.ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Значение DHT с пределом ожидания; null — значения нет или сеть недоступна.</summary>
    private static async Task<byte[]?> RunDhtValueAsync(
        Func<CancellationToken, Task<byte[]?>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            var task = operation(cancellationToken);
            var finished = await Task.WhenAny(task, Task.Delay(DhtTimeout, CancellationToken.None)).ConfigureAwait(false);

            return finished == task ? await task.ConfigureAwait(false) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Поднимает Kademlia DHT: поиск пиров, сегментов и голов (§5.5).
    /// DHT нужен только для сегментов журнала, поэтому поднимается по требованию:
    /// узел, который сегменты не ищет, не платит за фоновый цикл протокола.
    /// </summary>
    private bool EnsureDhtStarted()
    {
        lock (_dhtGate)
        {
            if (_dhtStarted)
            {
                return _dht is not null;
            }

            _dhtStarted = true;

            try
            {
                var dht = _peer.GetKadDht();
                if (dht is null)
                {
                    _dht = null;
                    return false;
                }

                _dht = dht;
                _dhtCts = new CancellationTokenSource();
                _dhtTask = Task.Run(() => dht.RunAsync(_dhtCts.Token), CancellationToken.None);

                // Ошибка фонового цикла не должна оставаться незамеченной.
                _ = _dhtTask.ContinueWith(task => _ = task.Exception, TaskScheduler.Default);

                // Известные пиры сразу попадают в таблицу маршрутизации.
                foreach (var peer in _knownPeers)
                {
                    AddToRoutingTable(peer);
                }

                return true;
            }
            catch (Exception)
            {
                // Нет DHT — сеть работает на gossipsub: это допустимо, но поиск
                // сегментов по указателям будет недоступен (§8.2).
                _dht = null;
                return false;
            }
        }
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
            var address = Multiaddress.Decode(multiaddress);

            // Роутер сам дозвонится и согласует протокол gossip через peer store.
            _peerStore.Discover([address]);

            lock (_dhtGate)
            {
                _knownPeers.Add(address);
            }

            // Пир сразу попадает в таблицу маршрутизации DHT: иначе поиск
            // указателей на сегменты не находит ничего (§5.5, §8.2, шаг 2).
            AddToRoutingTable(address);
        }
        catch (Exception)
        {
            // Некорректный адрес игнорируется: приложение не должно падать из-за ввода.
        }
    }

    /// <summary>
    /// Добавляет пира в таблицу маршрутизации Kademlia. Адрес инвайта несёт
    /// идентификатор пира, поэтому узел известен сразу, без ожидания identify.
    /// </summary>
    private void AddToRoutingTable(Multiaddress address)
    {
        if (_dht is null)
        {
            return;
        }

        try
        {
            var peerId = address.GetPeerId();
            if (peerId is null)
            {
                return;
            }

            var endpoint = address.GetEndpointPart();
            _dht.AddNode(peerId.ToDhtNode(new List<string> { endpoint.ToString() }));
        }
        catch (Exception)
        {
            // Адрес без идентификатора пира в DHT непригоден: gossip при этом работает.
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

        // Подписчиков на один вид сообщения может быть несколько: объявление
        // раздачи слушают и обмен медиа, и проверка в тестах (§4.2).
        var handlers = _messageHandlers.GetOrAdd(kind, _ => []);
        lock (handlers)
        {
            handlers.Add(handler);
        }

        return new Subscription(() =>
        {
            lock (handlers)
            {
                handlers.Remove(handler);
            }
        });
    }

    /// <summary>Есть ли подписчики на вид сообщения.</summary>
    private bool HasHandlers(string kind)
        => _messageHandlers.TryGetValue(kind, out var handlers) && handlers.Count > 0;

    /// <summary>Сообщение получают все подписчики вида: каждый отвечает сам за себя.</summary>
    private void DeliverToHandlers(string kind, SyncMessage message)
    {
        if (!_messageHandlers.TryGetValue(kind, out var handlers))
        {
            return;
        }

        Action<SyncMessage>[] snapshot;
        lock (handlers)
        {
            snapshot = [.. handlers];
        }

        foreach (var handler in snapshot)
        {
            try
            {
                handler(message);
            }
            catch (Exception)
            {
                // Ошибка подписчика не должна разрывать приём сообщений.
            }
        }
    }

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
        // Сообщение из сети: битый JSON и повторяющиеся ключи — отказ, а не падение (AC-13).
        if (JsonRead.ParseObject(bytes) is not JsonObject obj)
        {
            return;
        }

        var kind = JsonRead.String(obj, "kind");
        var channel = JsonRead.String(obj, "channel");

        if (obj["body"] is not JsonObject body)
        {
            return;
        }

        // Отправитель известен транспорту: сигналы звонка проверяются по нему (CA-03).
        var message = new SyncMessage(kind, channel, body, peerId.ToString());

        // Подписчик на вид сообщения получает его сразу: такие сообщения не занимают
        // общую очередь синхронизации.
        if (HasHandlers(kind))
        {
            DeliverToHandlers(kind, message);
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

    /// <summary>
    /// Топик по виду сообщения. Топик личного диалога уже готов: обе стороны
    /// подписываются на него напрямую, и prefixes здесь испортили бы адресацию (DM-02).
    /// </summary>
    private static string TopicIdFor(string kind, string channelId)
        => kind switch
        {
            SyncMessageKinds.Summary => SummaryTopicPrefix + channelId,
            SyncMessageKinds.Request => RequestTopicPrefix + channelId,
            SyncMessageKinds.Media => MediaTopicPrefix + channelId,
            SyncMessageKinds.Direct or SyncMessageKinds.DirectAck => channelId,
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
            lock (_dhtGate)
            {
                _dhtCts?.Cancel();
                _dhtCts?.Dispose();
                _dhtCts = null;
                _dht?.Dispose();
                _dht = null;
                _dhtStarted = false;
                _knownPeers.Clear();
            }
        }
        catch (Exception)
        {
            // Закрытие DHT не должно приводить к падению приложения.
        }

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
