using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Core.Media;
using Roy.Core.Protocol;
using Roy.Infrastructure.Calls;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Storage;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Устойчивость к убийству процесса во время загрузки и звонка (AC-14):
/// после перезапуска загрузка возобновляется без порчи данных, а звонок
/// корректно завершается с освобождением камеры, микрофона и звука.
/// </summary>
public sealed class ProcessKillTests : IDisposable
{
    private const int PieceLength = 16 * 1024;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "kill-" + Guid.NewGuid().ToString("N"));

    private readonly List<LibP2pSyncTransport> _transports = [];
    private readonly List<P2PCallService> _services = [];
    private readonly List<CallSignalFixture> _fixtures = [];

    public ProcessKillTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var service in _services)
        {
            service.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        foreach (var transport in _transports)
        {
            transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        foreach (var fixture in _fixtures)
        {
            fixture.Dispose();
        }

        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Файл кэша может быть ещё открыт: временный каталог теста не мешает.
            }
        }
    }

    [Fact]
    public async Task Загрузка_возобновляется_после_перезапуска_и_не_качает_заново()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = BuildContent(200_000);
        var mediaId = "media-resume";
        var network = new PieceNetwork(content);
        var cacheRoot = Path.Combine(_root, "cache-resume");

        // Загрузка оборвалась на середине: часть кусков уже лежит в кэше.
        var before = new FileMediaCache(cacheRoot);
        for (var index = 0; index < 3; index++)
        {
            before.SavePiece(mediaId, index, Slice(content, index));
        }

        // Процесс перезапущен: кэш открыт заново.
        var cache = new FileMediaCache(cacheRoot);
        var exchange = new MediaExchange(cache, network);

        var result = await exchange.FetchAsync("channel", Offer(mediaId, content), Layer(content), ct);

        Assert.True(result.Received, result.Error);
        Assert.Equal(content, result.Content);

        // Уже скачанные куски не запрашивались заново — докачаны только недостающие.
        Assert.Equal(Enumerable.Range(3, 10), network.Requested);

        // Собранный файл лежит в кэше целиком.
        Assert.Equal(content, await File.ReadAllBytesAsync(cache.FilePath(mediaId)!, ct));
    }

    [Fact]
    public async Task Битый_кусок_после_обрыва_перекачивается()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = BuildContent(200_000);
        var mediaId = "media-broken";
        var network = new PieceNetwork(content, corruptIndex: 2);
        var cache = new FileMediaCache(Path.Combine(_root, "cache-broken"));
        var exchange = new MediaExchange(cache, network);

        var result = await exchange.FetchAsync("channel", Offer(mediaId, content), Layer(content), ct);

        Assert.True(result.Received, result.Error);
        Assert.Equal(content, result.Content);

        // Битый кусок запрошен повторно и заменён правильным.
        Assert.True(network.Attempts.GetValueOrDefault(2) >= 2, "Битый кусок не перезапрошен.");
    }

    [Fact]
    public async Task Неверный_хеш_файла_не_оставляет_битых_кусков_в_кэше()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = BuildContent(200_000);
        var mediaId = "media-forged";
        var network = new PieceNetwork(content);
        var cache = new FileMediaCache(Path.Combine(_root, "cache-forged"));
        var exchange = new MediaExchange(cache, network);

        // Подписанный хеш не совпадает с файлом пира: файл не должен ни попасть
        // в кэш, ни оставить куски, которые сломают следующую попытку.
        var offer = Offer(mediaId, content) with { Sha256 = Hashing.Sha256Hex([1, 2, 3]) };

        var result = await exchange.FetchAsync("channel", offer, Layer(content), ct);

        Assert.False(result.Received);
        Assert.Null(cache.FilePath(mediaId));
        Assert.Null(cache.LoadPiece(mediaId, 0));
        Assert.Null(cache.LoadPiece(mediaId, 12));
    }

    [Fact]
    public void Активная_загрузка_не_остаётся_активной_после_перезапуска()
    {
        var root = Path.Combine(_root, "cache-active");
        var cache = new FileMediaCache(root);
        cache.Track("media-1", MediaKind.Video, 1000, 500, "channel");
        cache.SetActive("media-1", true);

        // Процесс перезапущен во время загрузки: активная запись больше не активна,
        // иначе она никогда не вытеснялась бы из кэша (MD-05).
        var reopened = new FileMediaCache(root);
        var entry = Assert.Single(reopened.ListEntries(), e => e.MediaId == "media-1");

        Assert.False(entry.Active);
        Assert.Equal(500, entry.BytesReceived);
    }

    [Fact]
    public void Кусок_пишется_целиком_без_временных_остатков()
    {
        var root = Path.Combine(_root, "cache-atomic");
        var cache = new FileMediaCache(root);
        var data = BuildContent(1000);

        cache.SavePiece("media-atomic", 0, data);

        Assert.Equal(data, cache.LoadPiece("media-atomic", 0));

        // Временных файлов не остаётся: под именем куска лежит либо целый файл,
        // либо ничего (AC-14).
        var pieces = Directory.GetFiles(Path.Combine(root, "media", "media-atomic", "pieces"));
        Assert.Single(pieces);
        Assert.All(pieces, path => Assert.False(path.EndsWith(".tmp", StringComparison.Ordinal)));
    }

    [Fact]
    public void Правило_восстановления_завершает_звонок_только_при_обрыве_медиа()
    {
        // Обрыв во время разговора — звонок завершается.
        Assert.True(CallRecovery.ShouldFinish(CallState.Active, CallLinkState.Disconnected));
        Assert.True(CallRecovery.ShouldFinish(CallState.Connecting, CallLinkState.Disconnected));
        Assert.True(CallRecovery.ShouldFinish(CallState.Connecting, CallLinkState.Closed));
        Assert.True(CallRecovery.ShouldFinish(CallState.Active, CallLinkState.Failed));

        // Пока идут переговоры, обрыв медиасоединения звонок не завершает:
        // сигнализация идёт другим путём, неотвеченный вызов ждёт своего времени.
        Assert.False(CallRecovery.ShouldFinish(CallState.OutgoingRinging, CallLinkState.Disconnected));
        Assert.False(CallRecovery.ShouldFinish(CallState.IncomingRinging, CallLinkState.Disconnected));
        Assert.False(CallRecovery.ShouldFinish(CallState.OutgoingRinging, CallLinkState.Failed));

        // Звонок, который уже закончился, не завершается повторно.
        Assert.False(CallRecovery.ShouldFinish(CallState.Ended, CallLinkState.Failed));
        Assert.False(CallRecovery.ShouldFinish(CallState.Idle, CallLinkState.Disconnected));
    }

    [Fact]
    public async Task Обрыв_во_время_переговоров_не_рвёт_звонок()
    {
        var ct = TestContext.Current.CancellationToken;

        var camera = new RecordingCamera();
        var microphone = new RecordingMicrophone();
        var speaker = new RecordingPlayback();
        var history = new List<CallHistoryEntry>();
        var transport = new SignalTransport();
        var service = CreateService(transport, camera, microphone, speaker, history);

        await service.StartAsync(ct);

        var started = await service.StartCallAsync(
            new CallPeerInfo("peer-1", "Второй", string.Empty, "/ip4/127.0.0.1/tcp/9000/p2p/peer-1", DateTimeOffset.UtcNow),
            video: true,
            ct);

        Assert.True(started, "Звонок не начался.");

        // Медиапоток ещё не идёт: обрыв соединения не должен рвать переговоры.
        service.NotifyLinkState(CallLinkState.Disconnected);
        await Task.Delay(1200, ct);

        Assert.Equal(CallState.OutgoingRinging, service.Status.State);
        Assert.False(camera.Stopped, "Камера освобождена во время переговоров.");
        Assert.False(microphone.Stopped, "Микрофон освобождён во время переговоров.");
        Assert.Empty(history);
    }

    [Fact]
    public async Task Обрыв_связи_во_время_разговора_завершает_звонок()
    {
        var ct = TestContext.Current.CancellationToken;
        var call = await CreateActiveCallAsync(ct);

        // Сеть пропала посреди разговора: звонок обязан завершиться, а устройства — освободиться.
        call.Caller.NotifyLinkState(CallLinkState.Disconnected);

        var finish = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < finish && call.Caller.Status.State != CallState.Failed)
        {
            await Task.Delay(50, ct);
        }

        Assert.Equal(CallState.Failed, call.Caller.Status.State);
        Assert.Contains("прервано", call.Caller.Status.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.True(call.Camera.Stopped, "Камера не освобождена.");
        Assert.True(call.Microphone.Stopped, "Микрофон не освобождён.");

        var entry = Assert.Single(call.History);
        Assert.Equal(nameof(CallState.Failed), entry.Status);
    }

    [Fact]
    public async Task Кратковременный_обрыв_не_рвёт_звонок()
    {
        var ct = TestContext.Current.CancellationToken;
        var call = await CreateActiveCallAsync(ct);

        // Поток на мгновение пропал и вернулся: звонок продолжается.
        call.Caller.NotifyLinkState(CallLinkState.Disconnected);
        await Task.Delay(50, ct);
        call.Caller.NotifyLinkState(CallLinkState.Connected);

        await Task.Delay(1500, ct);

        Assert.Equal(CallState.Active, call.Caller.Status.State);
        Assert.False(call.Camera.Stopped, "Камера освобождена при кратковременном обрыве.");
    }

    /// <summary>
    /// Два экземпляра движка звонка и доведённый до разговора вызов:
    /// сигналинг идёт по P2P-каналу, медиа — по двум соединениям (AC-14).
    /// </summary>
    private async Task<ActiveCall> CreateActiveCallAsync(CancellationToken cancellationToken)
    {
        var transportA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var transportB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.AddRange([transportA, transportB]);

        foreach (var transport in _transports)
        {
            await transport.StartAsync(cancellationToken);
        }

        transportA.AddPeer(transportB.ListenAddress);
        transportB.AddPeer(transportA.ListenAddress);

        var camera = new RecordingCamera();
        var microphone = new RecordingMicrophone();
        var history = new List<CallHistoryEntry>();
        var caller = CreateService(transportA, camera, microphone, new RecordingPlayback(), history);
        var callee = CreateService(transportB, new RecordingCamera(), new RecordingMicrophone(), new RecordingPlayback(), []);

        await caller.StartAsync(cancellationToken);
        await callee.StartAsync(cancellationToken);

        var incoming = new TaskCompletionSource<CallIncomingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        callee.IncomingCall += request => incoming.TrySetResult(request);

        var started = await caller.StartCallAsync(
            new CallPeerInfo(transportB.PeerId, "Второй", string.Empty, transportB.ListenAddress, DateTimeOffset.UtcNow),
            video: true,
            cancellationToken);

        Assert.True(started, "Звонок не начался.");

        var call = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(90), cancellationToken);
        Assert.True(await callee.AcceptCallAsync(call.CallId, video: true, cancellationToken));

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline && caller.Status.State != CallState.Active)
        {
            await Task.Delay(200, cancellationToken);
        }

        Assert.Equal(CallState.Active, caller.Status.State);

        // Соединение устоялось: его состояния больше не меняются.
        await Task.Delay(500, cancellationToken);

        return new ActiveCall(caller, callee, camera, microphone, history);
    }

    private sealed record ActiveCall(
        P2PCallService Caller,
        P2PCallService Callee,
        RecordingCamera Camera,
        RecordingMicrophone Microphone,
        List<CallHistoryEntry> History);

    private P2PCallService CreateService(
        INetworkSyncTransport transport,
        ICameraCapture camera,
        IMicrophoneCapture microphone,
        IAudioPlayback speaker,
        List<CallHistoryEntry> history)
    {
        var fixture = new CallSignalFixture(_root, "auth-" + Guid.NewGuid().ToString("N"));
        _fixtures.Add(fixture);

        var service = new P2PCallService(
            transport,
            new InMemoryPeers(),
            new InMemoryHistory(history),
            fixture.Authenticator,
            camera,
            microphone,
            speaker,
            new CallVideoProfile(320, 180, 15, 400),
            linkGrace: TimeSpan.FromMilliseconds(300));

        _services.Add(service);
        return service;
    }

    /// <summary>Описание раздачи: хеш файла, размер и длина куска.</summary>
    private static MediaOffer Offer(string mediaId, byte[] content)
    {
        var pieceCount = (content.Length + PieceLength - 1) / PieceLength;
        return new MediaOffer(
            mediaId,
            mediaId,
            Hashing.Sha256Hex(content),
            content.LongLength,
            PieceLength,
            pieceCount);
    }

    /// <summary>Хеши кусков из слоя медиаинфо (BEP 52).</summary>
    private static IReadOnlyList<byte[]> Layer(byte[] content)
        => MediaPieceHasher.ComputePieceLayer(content, PieceLength);

    /// <summary>Кусок файла по номеру.</summary>
    private static byte[] Slice(byte[] content, int index)
    {
        var offset = index * PieceLength;
        var length = Math.Min(PieceLength, content.Length - offset);
        return content.AsSpan(offset, length).ToArray();
    }

    /// <summary>Содержимое файла: детерминированные байты, отличающиеся от нулей.</summary>
    private static byte[] BuildContent(int length)
    {
        var content = new byte[length];
        for (var index = 0; index < length; index++)
        {
            content[index] = (byte)((index * 31 + (index >> 8)) & 0xFF);
        }

        return content;
    }

    /// <summary>
    /// Сеть, отдающая куски по запросу: пир отвечает сразу, без задержки.
    /// Битый кусок отдаётся один раз — так выглядит оборванная загрузка (AC-14).
    /// </summary>
    private sealed class PieceNetwork : INetworkSyncTransport
    {
        private readonly Queue<SyncMessage> _inbox = new();
        private readonly byte[] _content;
        private readonly int _corruptIndex;

        public PieceNetwork(byte[] content, int corruptIndex = -1)
        {
            _content = content;
            _corruptIndex = corruptIndex;
        }

        /// <summary>Номера запрошенных кусков — по ним видно, что качалось заново.</summary>
        public List<int> Requested { get; } = [];

        /// <summary>Сколько раз запрашивался каждый кусок.</summary>
        public Dictionary<int, int> Attempts { get; } = [];

        public bool IsAvailable => true;

        public string Description => "Сеть с кусками";

        public string PeerId => "piece-peer";

        public string ListenAddress => "piece";

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void AddPeer(string multiaddress)
        {
        }

        public void SubscribeChannel(string channelId)
        {
        }

        public void UnsubscribeChannel(string channelId)
        {
        }

        public void SubscribeTopic(string topicId)
        {
        }

        public void UnsubscribeTopic(string topicId)
        {
        }

        public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SignedEvent>>([]);

        public Task PublishMessageAsync(SyncMessage message, CancellationToken cancellationToken = default)
        {
            if (!string.Equals(message.Kind, SyncMessageKinds.Media, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            var action = message.Payload["action"]?.GetValue<string>() ?? string.Empty;
            if (!string.Equals(action, MediaMessageKinds.Request, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            var mediaId = message.Payload["mediaId"]?.GetValue<string>() ?? string.Empty;
            var index = message.Payload["index"]?.GetValue<int>() ?? -1;

            Requested.Add(index);
            Attempts[index] = Attempts.GetValueOrDefault(index) + 1;

            var data = Slice(_content, index);

            // Первый ответ по битому куску отдаётся испорченным: так выглядит
            // файл, оставшийся после убийства процесса.
            if (index == _corruptIndex && Attempts[index] == 1)
            {
                data[0] ^= 0xFF;
            }

            var piece = new MediaPieceMessage(mediaId, index, Hashing.Sha256Hex(data), data);
            var body = piece.ToJson();
            body["action"] = MediaMessageKinds.Piece;

            _inbox.Enqueue(new SyncMessage(SyncMessageKinds.Media, message.Channel, body));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SyncMessage>> ReceiveMessagesAsync(CancellationToken cancellationToken = default)
        {
            var result = new List<SyncMessage>();
            while (_inbox.TryDequeue(out var message))
            {
                result.Add(message);
            }

            return Task.FromResult<IReadOnlyList<SyncMessage>>(result);
        }

        public IDisposable SubscribeMessages(string kind, Action<SyncMessage> handler) => new NoopSubscription();

        public Task PublishSegmentAsync(SegmentPointer pointer, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishChannelHeadsAsync(ChannelHeads heads, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishManifestAsync(string channelId, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<string>> FindManifestProvidersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<byte[]?> DownloadManifestAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        public Task<IReadOnlyList<SegmentPointer>> FindSegmentPointersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SegmentPointer>>([]);

        public Task<byte[]?> DownloadSegmentAsync(string hash, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        private sealed class NoopSubscription : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    /// <summary>Сеть для сигналов звонка: сообщения просто записываются.</summary>
    private sealed class SignalTransport : INetworkSyncTransport
    {
        private readonly Queue<SyncMessage> _inbox = new();

        public bool IsAvailable => true;

        public string Description => "Сеть сигналов";

        public string PeerId => "signal-peer";

        public string ListenAddress => "signal";

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void AddPeer(string multiaddress)
        {
        }

        public void SubscribeChannel(string channelId)
        {
        }

        public void UnsubscribeChannel(string channelId)
        {
        }

        public void SubscribeTopic(string topicId)
        {
        }

        public void UnsubscribeTopic(string topicId)
        {
        }

        public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SignedEvent>>([]);

        public Task PublishMessageAsync(SyncMessage message, CancellationToken cancellationToken = default)
        {
            _inbox.Enqueue(message);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SyncMessage>> ReceiveMessagesAsync(CancellationToken cancellationToken = default)
        {
            var result = new List<SyncMessage>();
            while (_inbox.TryDequeue(out var message))
            {
                result.Add(message);
            }

            return Task.FromResult<IReadOnlyList<SyncMessage>>(result);
        }

        public IDisposable SubscribeMessages(string kind, Action<SyncMessage> handler) => new NoopSubscription();

        public Task PublishSegmentAsync(SegmentPointer pointer, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishChannelHeadsAsync(ChannelHeads heads, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishManifestAsync(string channelId, byte[] content, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<string>> FindManifestProvidersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<byte[]?> DownloadManifestAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        public Task<IReadOnlyList<SegmentPointer>> FindSegmentPointersAsync(string channelId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SegmentPointer>>([]);

        public Task<byte[]?> DownloadSegmentAsync(string hash, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        private sealed class NoopSubscription : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class InMemoryPeers : IPeerDirectory
    {
        public Task SavePeerAsync(CallPeerInfo peer, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<CallPeerInfo>> ListPeersAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CallPeerInfo>>([]);

        public Task RemovePeerAsync(string peerId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class InMemoryHistory(List<CallHistoryEntry> entries) : ICallHistoryStore
    {
        public Task AddAsync(CallHistoryEntry entry, CancellationToken cancellationToken = default)
        {
            lock (entries)
            {
                entries.Add(entry);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<CallHistoryEntry>> ListAsync(CancellationToken cancellationToken = default)
        {
            lock (entries)
            {
                return Task.FromResult<IReadOnlyList<CallHistoryEntry>>([.. entries]);
            }
        }
    }

    /// <summary>Камера с фиксацией освобождения устройства (CA-08).</summary>
    private sealed class RecordingCamera : ICameraCapture
    {
        public bool IsAvailable => true;

        public bool IsReady => true;

        public int LastStartError => 0;

        public IReadOnlyList<string> Devices => ["Тестовая камера"];

        public string DeviceName => "Тестовая камера";

        /// <summary>Устройство освобождено.</summary>
        public bool Stopped { get; private set; }

        public bool Start(int deviceIndex = 0) => true;

        public void Stop() => Stopped = true;

        public bool TryCapture(out byte[] pixels, out int width, out int height)
        {
            pixels = new byte[320 * 180 * 4];
            width = 320;
            height = 180;
            return true;
        }

        public void Rotate()
        {
        }
    }

    /// <summary>Микрофон с фиксацией освобождения устройства (CA-08).</summary>
    private sealed class RecordingMicrophone : IMicrophoneCapture
    {
        public bool IsAvailable => true;

        public string DeviceName => "Тестовый микрофон";

        /// <summary>Устройство освобождено.</summary>
        public bool Stopped { get; private set; }

        public bool Start() => true;

        public void Stop() => Stopped = true;

        public bool TryRead(out short[] pcm)
        {
            pcm = [];
            return false;
        }
    }

    /// <summary>Вывод звука с фиксацией освобождения устройства (CA-08).</summary>
    private sealed class RecordingPlayback : IAudioPlayback
    {
        public bool IsAvailable => true;

        public string DeviceName => "Тестовый звук";

        /// <summary>Устройство освобождено.</summary>
        public bool Stopped { get; private set; }

        public bool Start() => true;

        public void Stop() => Stopped = true;

        public void Play(short[] pcm)
        {
        }

        public void SetMuted(bool muted)
        {
        }
    }
}
