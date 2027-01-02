using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Infrastructure.Calls;
using Roy.Infrastructure.Storage;
using SIPSorcery.Net;

namespace Roy.Core.Tests;

/// <summary>
/// Настройки звонков (ST-01, CA-05, CA-10): адреса STUN и TURN сохраняются локально,
/// применяются к следующему звонку и переживают перезапуск приложения.
/// </summary>
public sealed class CallSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "call-settings-" + Guid.NewGuid().ToString("N"));

    private readonly LiteDbLocalStore _store;

    public CallSettingsTests()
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
    public async Task По_умолчанию_адресов_нет()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = new CallSettingsService(_store, CallIceSettings.Empty);

        var settings = await service.InitializeAsync(ct);

        Assert.Empty(settings.IceServers);
        Assert.False(settings.AlwaysUseTurn);
        Assert.False(service.Current.HasTurn);
    }

    [Fact]
    public async Task Адрес_turn_сохраняется_и_действует_для_следующего_звонка()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = new CallSettingsService(_store, CallIceSettings.Empty);

        var result = await service.SaveAsync("turn:user:secret@turn.example.org:3478", false, ct);

        Assert.Empty(result.Rejected);
        Assert.Contains("turn:user:secret@turn.example.org:3478", result.Settings.IceServers);
        Assert.True(service.Current.HasTurn);
        Assert.Equal(
            "turn:user:secret@turn.example.org:3478",
            await _store.GetSettingAsync(CallSettingsService.IceServersSettingKey, ct));
    }

    [Fact]
    public async Task Неверные_адреса_отбрасываются_и_называются()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = new CallSettingsService(_store, CallIceSettings.Empty);

        var result = await service.SaveAsync(
            "http://example.org\nstun:stun.example.org:3478",
            false,
            ct);

        Assert.Single(result.Rejected);
        Assert.Equal("http://example.org", result.Rejected[0]);
        Assert.Single(result.Settings.IceServers);
        Assert.Equal("stun:stun.example.org:3478", result.Settings.IceServers[0]);
    }

    [Fact]
    public async Task Адреса_из_запуска_остаются_в_силе()
    {
        var ct = TestContext.Current.CancellationToken;
        var defaults = CallIceSettings.Parse(["stun:stun.example.org:3478"], out _);
        var service = new CallSettingsService(_store, defaults);

        var result = await service.SaveAsync("turn:turn.example.org:3478", false, ct);

        Assert.Equal(2, result.Settings.IceServers.Count);
        Assert.Contains("stun:stun.example.org:3478", result.Settings.IceServers);
        Assert.Contains("turn:turn.example.org:3478", result.Settings.IceServers);
    }

    [Fact]
    public async Task Режим_всегда_через_turn_сохраняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = new CallSettingsService(_store, CallIceSettings.Empty);

        await service.SaveAsync("turn:turn.example.org:3478", true, ct);

        Assert.True(service.Current.RelayOnly);
        Assert.Equal("1", await _store.GetSettingAsync(CallSettingsService.AlwaysUseTurnSettingKey, ct));
    }

    [Fact]
    public async Task Без_адреса_turn_релейный_режим_не_включается()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = new CallSettingsService(_store, CallIceSettings.Empty);

        await service.SaveAsync("stun:stun.example.org:3478", true, ct);

        // Без TURN релейных кандидатов не будет вовсе: прямое соединение должно остаться.
        Assert.False(service.Current.RelayOnly);
        Assert.False(service.Current.HasTurn);
    }

    [Fact]
    public async Task Настройки_переживают_перезапуск()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new CallSettingsService(_store, CallIceSettings.Empty);
        await first.SaveAsync("turn:turn.example.org:3478", true, ct);

        var second = new CallSettingsService(_store, CallIceSettings.Empty);
        var settings = await second.InitializeAsync(ct);

        Assert.True(settings.AlwaysUseTurn);
        Assert.True(second.Current.HasTurn);
        Assert.True(second.Current.RelayOnly);
    }

    [Fact]
    public void Текст_адресов_разбирается_по_строкам()
    {
        var settings = CallIceSettings.ParseText(
            "stun:stun.example.org:3478\r\nturn:turn.example.org:3478",
            out var rejected);

        Assert.Empty(rejected);
        Assert.Equal(2, settings.Servers.Count);
        Assert.True(settings.HasTurn);
    }

    [Fact]
    public void В_режиме_релея_прямые_кандидаты_не_собираются()
    {
        var settings = new CallIceSettings(["turn:turn.example.org:3478"], true, true);

        var configuration = CallIceConfiguration.Build(settings);

        Assert.Equal(RTCIceTransportPolicy.relay, configuration.iceTransportPolicy);
    }

    [Fact]
    public void По_умолчанию_прямое_соединение_предпочтительнее()
    {
        var configuration = CallIceConfiguration.Build(new CallIceSettings(["stun:stun.example.org:3478"], false));

        Assert.Equal(RTCIceTransportPolicy.all, configuration.iceTransportPolicy);
    }

    [Fact]
    public void Сервис_звонка_берёт_ice_из_настроек_перед_звонком()
    {
        var provider = new FakeIceProvider(new CallIceSettings(["turn:turn.example.org:3478"], true, true));

        // Остальные зависимости не участвуют в сборе настроек ICE.
        var service = new P2PCallService(null!, null!, null!, null!, null!, null!, null!, iceProvider: provider);

        Assert.True(service.CurrentIce.HasTurn);
        Assert.Single(service.BuildIceConfiguration().iceServers);

        // Смена настроек видна сразу: новый звонок идёт по обновлённым адресам.
        provider.Current = new CallIceSettings(["stun:stun.example.org:3478"], false);

        Assert.False(service.CurrentIce.HasTurn);
        Assert.Single(service.BuildIceConfiguration().iceServers);
    }

    /// <summary>Источник настроек ICE с меняющимся значением.</summary>
    private sealed class FakeIceProvider : ICallIceProvider
    {
        public FakeIceProvider(CallIceSettings current) => Current = current;

        public CallIceSettings Current { get; set; }
    }
}
