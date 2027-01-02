using Roy.Application.UseCases;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Состояние фоновой работы в трее и уведомлениях (ST-02, ST-03): пользователь должен
/// видеть, что приложение раздаёт, что ждёт сеть или зарядку, и получать уведомление,
/// когда состояние меняется.
/// </summary>
public sealed class BackgroundStatusTests : IDisposable
{
    private const long Gib = 1024L * 1024L * 1024L;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "bgstatus-" + Guid.NewGuid().ToString("N"));

    private readonly LiteDbLocalStore _store;
    private readonly FileMediaCache _cache;
    private readonly FakeTray _tray = new();
    private readonly FakeNotifier _notifier = new();
    private readonly FakeNetwork _network = new();
    private readonly FakePower _power = new();

    public BackgroundStatusTests()
    {
        Directory.CreateDirectory(_root);
        _store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _cache = new FileMediaCache(Path.Combine(_root, "cache"), new SystemClock());
    }

    public void Dispose()
    {
        _store.Dispose();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Без_фонового_режима_трей_не_трогается()
    {
        var ct = TestContext.Current.CancellationToken;
        var (reporter, _) = Create();

        await reporter.UpdateAsync(ct);

        Assert.Empty(_tray.Tooltips);
        Assert.Empty(_notifier.Notifications);
    }

    [Fact]
    public async Task Подсказка_трей_говорит_о_готовности_к_звонкам()
    {
        var ct = TestContext.Current.CancellationToken;
        var (reporter, background) = Create();
        await background.SetEnabledAsync(true, ct);

        await reporter.UpdateAsync(ct);

        var tooltip = Assert.Single(_tray.Tooltips);
        Assert.Contains("готов принимать звонки", tooltip);
        Assert.Empty(_notifier.Notifications);
    }

    [Fact]
    public async Task О_смене_состояния_приходит_уведомление()
    {
        var ct = TestContext.Current.CancellationToken;
        var (reporter, background) = Create();
        await background.SetEnabledAsync(true, ct);

        await reporter.UpdateAsync(ct);
        Assert.Empty(_notifier.Notifications);

        // Сеть стала тарифицируемой: раздача приостановлена (MD-06, ST-03).
        _network.IsUnmetered = false;
        await reporter.UpdateAsync(ct);

        var notification = Assert.Single(_notifier.Notifications);
        Assert.Equal(SystemNotificationKind.Background, notification.Kind);
        Assert.Contains("приостановлены", notification.Text);
        Assert.Contains("приостановлены", _tray.Tooltips[^1]);

        // Сеть вернулась: раздача возобновилась, пришло второе уведомление.
        _network.IsUnmetered = true;
        await reporter.UpdateAsync(ct);

        Assert.Equal(2, _notifier.Notifications.Count);
        Assert.Contains("возобновлена", _notifier.Notifications[1].Text);
    }

    [Fact]
    public async Task Питание_не_от_сети_тоже_останавливает_раздачу()
    {
        var ct = TestContext.Current.CancellationToken;
        var (reporter, background) = Create();
        await background.SetEnabledAsync(true, ct);

        await reporter.UpdateAsync(ct);

        _power.IsOnAcPower = false;
        await reporter.UpdateAsync(ct);

        var notification = Assert.Single(_notifier.Notifications);
        Assert.Contains("питание не от сети", notification.Text);
    }

    /// <summary>Политика передач, фоновый режим и репортер состояния.</summary>
    private (BackgroundStatusReporter Reporter, BackgroundMode Background) Create()
    {
        var policy = new MediaPolicyEngine(
            _cache,
            _store,
            new FakeStorage(),
            _network,
            _power);

        var background = new BackgroundMode(_store, new FakeRunner());

        return (new BackgroundStatusReporter(policy, background, _tray, _notifier), background);
    }

    private sealed class FakeStorage : IDeviceStorage
    {
        public long TotalBytes => 64 * Gib;

        public long FreeBytes => 32 * Gib;
    }

    private sealed class FakeNetwork : INetworkConditions
    {
        public bool IsConnected => true;

        public bool IsUnmetered { get; set; } = true;
    }

    private sealed class FakePower : IPowerConditions
    {
        public bool IsOnAcPower { get; set; } = true;
    }

    private sealed class FakeRunner : IBackgroundRunner
    {
        public bool IsBackgroundSupported => true;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>Значок трея: записывает подсказки, которые видел пользователь.</summary>
    private sealed class FakeTray : ITrayIcon
    {
        public List<string> Tooltips { get; } = [];

        public bool IsSupported => true;

        public bool IsVisible => true;

        public event Action? OpenRequested
        {
            add { }
            remove { }
        }

        public event Action? ExitRequested
        {
            add { }
            remove { }
        }

        public void Show(string tooltip) => Tooltips.Add(tooltip);

        public void Hide()
        {
        }
    }

    /// <summary>Системные уведомления: записывает, что пришло пользователю.</summary>
    private sealed class FakeNotifier : ISystemNotifier
    {
        public List<SystemNotification> Notifications { get; } = [];

        public bool IsSupported => true;

        public void Show(SystemNotification notification) => Notifications.Add(notification);
    }
}
