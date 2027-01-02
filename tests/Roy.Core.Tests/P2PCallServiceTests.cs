using Roy.Application.Abstractions;
using Roy.Core.Calls;
using Roy.Infrastructure.Calls;
using Roy.Infrastructure.Sync;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Продуктовый движок звонка 1:1 между двумя экземплярами (§5.10, CA-03, CA-07):
/// сигналинг идёт по P2P-каналу, медиа — по двум соединениям, по одному на каждое
/// направление. Проверяется двусторонний обмен видео и звуком и запись в журнал звонков.
/// </summary>
public sealed class P2PCallServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "call-service-" + Guid.NewGuid().ToString("N"));

    private readonly List<LibP2pSyncTransport> _transports = [];
    private readonly List<P2PCallService> _services = [];
    private readonly List<CallSignalFixture> _fixtures = [];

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
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Движок_передаёт_видео_и_звук_в_обе_сторонах()
    {
        var ct = TestContext.Current.CancellationToken;

        var transportA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var transportB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.AddRange([transportA, transportB]);

        foreach (var transport in _transports)
        {
            await transport.StartAsync(ct);
        }

        transportA.AddPeer(transportB.ListenAddress);
        transportB.AddPeer(transportA.ListenAddress);

        var playbackA = new RecordingPlayback();
        var playbackB = new RecordingPlayback();
        var historyA = new InMemoryHistory();
        var serviceA = CreateService(transportA, playbackA, historyA);
        var serviceB = CreateService(transportB, playbackB, new InMemoryHistory());

        await serviceA.StartAsync(ct);
        await serviceB.StartAsync(ct);

        var incoming = new TaskCompletionSource<CallIncomingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        serviceB.IncomingCall += request => incoming.TrySetResult(request);

        var videoToB = new TaskCompletionSource<CallVideoFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var videoToA = new TaskCompletionSource<CallVideoFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        serviceB.RemoteVideoReceived += frame => videoToB.TrySetResult(frame);
        serviceA.RemoteVideoReceived += frame => videoToA.TrySetResult(frame);

        // Вызывающий звонит второму экземпляру (CA-01).
        var started = await serviceA.StartCallAsync(
            new CallPeerInfo(transportB.PeerId, "Второй", string.Empty, transportB.ListenAddress, DateTimeOffset.UtcNow),
            video: true,
            ct);

        Assert.True(started, "Звонок не начался.");

        var call = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(90), ct);
        Assert.False(string.IsNullOrEmpty(call.CallId));

        // Вызываемый принимает вызов с видео (CA-01).
        var accepted = await serviceB.AcceptCallAsync(call.CallId, video: true, ct);
        Assert.True(accepted, "Вызов не принят.");

        // Видео идёт в обе стороны: два соединения, по одному на направление.
        var frameToB = await videoToB.Task.WaitAsync(TimeSpan.FromSeconds(90), ct);
        var frameToA = await videoToA.Task.WaitAsync(TimeSpan.FromSeconds(90), ct);

        Assert.True(frameToB.Width > 0);
        Assert.True(frameToB.Height > 0);
        Assert.NotEmpty(frameToB.Pixels);
        Assert.True(frameToA.Width > 0);
        Assert.True(frameToA.Height > 0);
        Assert.NotEmpty(frameToA.Pixels);

        // Звук собеседника доходит в обоих направлениях.
        await playbackA.WaitForAudioAsync(TimeSpan.FromSeconds(60), ct);
        await playbackB.WaitForAudioAsync(TimeSpan.FromSeconds(60), ct);

        // Звонок завершается и попадает в журнал (CA-08, CA-09).
        await serviceA.EndCallAsync(call.CallId, ct);

        var history = await historyA.ListAsync(ct);
        Assert.NotEmpty(history);
        Assert.Equal(call.CallId, history[0].CallId);
    }

    [Fact]
    public async Task Ответ_только_со_звуком_отключает_видео_у_вызывающего()
    {
        var ct = TestContext.Current.CancellationToken;

        var transportA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var transportB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.AddRange([transportA, transportB]);

        foreach (var transport in _transports)
        {
            await transport.StartAsync(ct);
        }

        transportA.AddPeer(transportB.ListenAddress);
        transportB.AddPeer(transportA.ListenAddress);

        var serviceA = CreateService(transportA, new RecordingPlayback(), new InMemoryHistory());
        var serviceB = CreateService(transportB, new RecordingPlayback(), new InMemoryHistory());

        await serviceA.StartAsync(ct);
        await serviceB.StartAsync(ct);

        var incoming = new TaskCompletionSource<CallIncomingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        serviceB.IncomingCall += request => incoming.TrySetResult(request);

        var videoToB = new TaskCompletionSource<CallVideoFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        serviceB.RemoteVideoReceived += frame => videoToB.TrySetResult(frame);

        await serviceA.StartCallAsync(
            new CallPeerInfo(transportB.PeerId, "Второй", string.Empty, transportB.ListenAddress, DateTimeOffset.UtcNow),
            video: true,
            ct);

        var call = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(90), ct);

        // «Только звук»: видео не передаётся ни в одну сторону (CA-01).
        Assert.True(await serviceB.AcceptCallAsync(call.CallId, video: false, ct));

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline && serviceA.Status.Video)
        {
            await Task.Delay(200, ct);
        }

        Assert.False(serviceA.Status.Video, "Видео не отключено у вызывающего.");
        Assert.False(serviceB.Status.Video, "Видео не отключено у вызываемого.");
        Assert.False(videoToB.Task.IsCompletedSuccessfully, "Видео передано, хотя выбран звуковой режим.");
    }

    /// <summary>
    /// Таймер звонка в интерфейсе идёт: во время разговора статус обновляется
    /// раз в секунду, поэтому длительность растёт, а не замирает на нуле (CA-07).
    /// </summary>
    [Fact]
    public async Task Таймер_звонка_обновляется_во_время_разговора()
    {
        var ct = TestContext.Current.CancellationToken;

        var transportA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var transportB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.AddRange([transportA, transportB]);

        foreach (var transport in _transports)
        {
            await transport.StartAsync(ct);
        }

        transportA.AddPeer(transportB.ListenAddress);
        transportB.AddPeer(transportA.ListenAddress);

        var serviceA = CreateService(transportA, new RecordingPlayback(), new InMemoryHistory());
        var serviceB = CreateService(transportB, new RecordingPlayback(), new InMemoryHistory());

        await serviceA.StartAsync(ct);
        await serviceB.StartAsync(ct);

        var incoming = new TaskCompletionSource<CallIncomingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        serviceB.IncomingCall += request => incoming.TrySetResult(request);

        var statuses = new List<CallUiStatus>();
        serviceA.StatusChanged += status =>
        {
            lock (statuses)
            {
                statuses.Add(status);
            }
        };

        await serviceA.StartCallAsync(
            new CallPeerInfo(transportB.PeerId, "Второй", string.Empty, transportB.ListenAddress, DateTimeOffset.UtcNow),
            video: true,
            ct);

        var call = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(90), ct);
        Assert.True(await serviceB.AcceptCallAsync(call.CallId, video: true, ct));

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline && serviceA.Status.State != CallState.Active)
        {
            await Task.Delay(200, ct);
        }

        Assert.Equal(CallState.Active, serviceA.Status.State);

        var firstDuration = serviceA.Status.DurationSeconds;
        int countAtStart;
        lock (statuses)
        {
            countAtStart = statuses.Count;
        }

        // Ждём следующего обновления статуса: таймер звонка идёт раз в секунду,
        // но под нагрузкой машины интервал может растянуться — ждём с запасом.
        var statusDeadline = DateTime.UtcNow.AddSeconds(30);
        int countAfter;
        while (DateTime.UtcNow < statusDeadline)
        {
            lock (statuses)
            {
                countAfter = statuses.Count;
            }

            if (countAfter > countAtStart)
            {
                break;
            }

            await Task.Delay(200, ct);
        }

        CallUiStatus last;
        lock (statuses)
        {
            last = statuses[^1];
            countAfter = statuses.Count;
        }

        Assert.True(countAfter > countAtStart, "Статус звонка не обновлялся во время разговора.");
        Assert.True(last.DurationSeconds > firstDuration, "Таймер звонка не идёт.");
        Assert.Equal(CallState.Active, last.State);
    }

    /// <summary>
    /// Неответный входящий вызов: вызывающий завершил звонок, не дождавшись ответа.
    /// В журнале принимающей стороны появляется запись «пропущен» (CA-06).
    /// </summary>
    [Fact]
    public async Task Неответный_входящий_вызов_записывается_пропущенным()
    {
        var ct = TestContext.Current.CancellationToken;

        var transportA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var transportB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.AddRange([transportA, transportB]);

        foreach (var transport in _transports)
        {
            await transport.StartAsync(ct);
        }

        transportA.AddPeer(transportB.ListenAddress);
        transportB.AddPeer(transportA.ListenAddress);

        var historyB = new InMemoryHistory();
        var serviceA = CreateService(transportA, new RecordingPlayback(), new InMemoryHistory());
        var serviceB = CreateService(transportB, new RecordingPlayback(), historyB);

        await serviceA.StartAsync(ct);
        await serviceB.StartAsync(ct);

        var incoming = new TaskCompletionSource<CallIncomingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        serviceB.IncomingCall += request => incoming.TrySetResult(request);

        await serviceA.StartCallAsync(
            new CallPeerInfo(transportB.PeerId, "Второй", string.Empty, transportB.ListenAddress, DateTimeOffset.UtcNow),
            video: false,
            ct);

        var call = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(90), ct);

        // Вызывающий завершает звонок, не дождавшись ответа.
        await serviceA.EndCallAsync(call.CallId, ct);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        CallHistoryEntry? entry = null;

        while (DateTime.UtcNow < deadline)
        {
            var entries = await historyB.ListAsync(ct);
            if (entries.Count > 0)
            {
                entry = entries[0];
                break;
            }

            await Task.Delay(200, ct);
        }

        Assert.NotNull(entry);
        Assert.Equal(nameof(CallState.Missed), entry!.Status);
        Assert.False(entry.Outgoing);
    }

    private P2PCallService CreateService(
        LibP2pSyncTransport transport,
        RecordingPlayback playback,
        ICallHistoryStore history)
    {
        var peers = new InMemoryPeers();

        var fixture = new CallSignalFixture(_root, "svc-" + Guid.NewGuid().ToString("N"));
        _fixtures.Add(fixture);

        var service = new P2PCallService(
            transport,
            peers,
            history,
            fixture.Authenticator,
            new SyntheticCameraCapture(320, 180),
            new SyntheticMicrophoneCapture(),
            playback,
            new CallVideoProfile(320, 180, 15, 400));

        _services.Add(service);
        return service;
    }

    private sealed class InMemoryPeers : IPeerDirectory
    {
        private readonly Dictionary<string, CallPeerInfo> _peers = [];

        public Task SavePeerAsync(CallPeerInfo peer, CancellationToken cancellationToken = default)
        {
            lock (_peers)
            {
                _peers[peer.PeerId] = peer;
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<CallPeerInfo>> ListPeersAsync(CancellationToken cancellationToken = default)
        {
            lock (_peers)
            {
                return Task.FromResult<IReadOnlyList<CallPeerInfo>>(_peers.Values.ToArray());
            }
        }

        public Task RemovePeerAsync(string peerId, CancellationToken cancellationToken = default)
        {
            lock (_peers)
            {
                _peers.Remove(peerId);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryHistory : ICallHistoryStore
    {
        private readonly List<CallHistoryEntry> _entries = [];

        public Task AddAsync(CallHistoryEntry entry, CancellationToken cancellationToken = default)
        {
            lock (_entries)
            {
                _entries.Add(entry);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<CallHistoryEntry>> ListAsync(CancellationToken cancellationToken = default)
        {
            lock (_entries)
            {
                return Task.FromResult<IReadOnlyList<CallHistoryEntry>>([.. _entries]);
            }
        }
    }

    /// <summary>Вывод звука с фиксацией факта получения пакета.</summary>
    private sealed class RecordingPlayback : IAudioPlayback
    {
        private readonly TaskCompletionSource<bool> _received = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsAvailable => true;

        public string DeviceName => "Тестовая заглушка";

        public bool Start() => true;

        public void Stop()
        {
        }

        public void Play(short[] pcm)
        {
            if (pcm.Length > 0)
            {
                _received.TrySetResult(true);
            }
        }

        public void SetMuted(bool muted)
        {
        }

        public Task WaitForAudioAsync(TimeSpan timeout, CancellationToken cancellationToken)
            => _received.Task.WaitAsync(timeout, cancellationToken);
    }
}
