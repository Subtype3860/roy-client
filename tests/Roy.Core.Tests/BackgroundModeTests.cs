using Roy.Application.UseCases;
using Roy.Infrastructure.Storage;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Фоновый режим (CA-06, ST-01, §4.3, Q-09): по умолчанию выключен, трей
/// поднимается только по явному выбору пользователя, автозапуск после
/// перезагрузки сам не включается.
/// </summary>
public sealed class BackgroundModeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "background-" + Guid.NewGuid().ToString("N"));

    private readonly LiteDbLocalStore _store;
    private readonly FakeBackgroundRunner _runner = new();
    private readonly FakeAutoStart _autoStart = new();

    public BackgroundModeTests()
    {
        Directory.CreateDirectory(_root);
        _store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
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
    public async Task Фон_по_умолчанию_выключен()
    {
        var ct = TestContext.Current.CancellationToken;
        var mode = new BackgroundMode(_store, _runner, _autoStart);

        await mode.InitializeAsync(ct);

        Assert.False(mode.IsEnabled);
        Assert.False(mode.IsAutoStartEnabled);
        Assert.False(_runner.IsStarted);
    }

    [Fact]
    public async Task Включение_фона_поднимает_трей()
    {
        var ct = TestContext.Current.CancellationToken;
        var mode = new BackgroundMode(_store, _runner, _autoStart);

        await mode.SetEnabledAsync(true, ct);

        Assert.True(mode.IsEnabled);
        Assert.True(_runner.IsStarted);
        Assert.Equal("1", await _store.GetSettingAsync(BackgroundMode.TraySettingKey, ct));
    }

    [Fact]
    public async Task Выключение_фона_убирает_трей()
    {
        var ct = TestContext.Current.CancellationToken;
        var mode = new BackgroundMode(_store, _runner, _autoStart);

        await mode.SetEnabledAsync(true, ct);
        await mode.SetEnabledAsync(false, ct);

        Assert.False(mode.IsEnabled);
        Assert.False(_runner.IsStarted);
        Assert.Equal("0", await _store.GetSettingAsync(BackgroundMode.TraySettingKey, ct));
    }

    [Fact]
    public async Task Фон_переживает_перезапуск()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new BackgroundMode(_store, _runner, _autoStart);
        await first.SetEnabledAsync(true, ct);

        // Новый запуск приложения: трей поднимается, потому что режим включал пользователь.
        var second = new BackgroundMode(_store, _runner, _autoStart);
        await second.InitializeAsync(ct);

        Assert.True(second.IsEnabled);
        Assert.True(_runner.IsStarted);
    }

    [Fact]
    public async Task Автозапуск_не_включается_сам()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.SetSettingAsync(BackgroundMode.AutoStartSettingKey, "1", ct);

        var mode = new BackgroundMode(_store, _runner, _autoStart);
        await mode.InitializeAsync(ct);

        // Настройка сохранена, но систему никто не трогает: автозапуск включается
        // только по явному действию пользователя (Q-09).
        Assert.True(mode.IsAutoStartEnabled);
        Assert.False(_autoStart.IsEnabled);
    }

    [Fact]
    public async Task Без_трей_фон_включить_нельзя()
    {
        var ct = TestContext.Current.CancellationToken;
        _runner.Supported = false;

        var mode = new BackgroundMode(_store, _runner, _autoStart);
        await mode.SetEnabledAsync(true, ct);

        Assert.False(mode.IsEnabled);
        Assert.False(_runner.IsStarted);
    }

    [Fact]
    public async Task Автозапуск_без_поддержки_не_включается()
    {
        var ct = TestContext.Current.CancellationToken;
        var mode = new BackgroundMode(_store, _runner, autoStart: null);

        await mode.SetAutoStartAsync(true, ct);

        Assert.False(mode.IsAutoStartEnabled);
    }

    /// <summary>Заглушка фонового режима: запоминает, был ли поднят трей.</summary>
    private sealed class FakeBackgroundRunner : IBackgroundRunner
    {
        public bool Supported { get; set; } = true;

        public bool IsStarted { get; private set; }

        public bool IsBackgroundSupported => Supported;

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            if (Supported)
            {
                IsStarted = true;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            IsStarted = false;
            return Task.CompletedTask;
        }
    }

    /// <summary>Заглушка автозапуска: помнит, включали ли его.</summary>
    private sealed class FakeAutoStart : IAutoStartService
    {
        public bool IsSupported => true;

        public bool IsEnabled { get; private set; }

        public void SetEnabled(bool enabled) => IsEnabled = enabled;
    }
}
