using Roy.Core.Calls;
using Roy.Infrastructure.Calls;

namespace Roy.Core.Tests;

/// <summary>
/// Настройки ICE звонка (CA-05): адреса STUN/TURN разбираются, а неверные отбрасываются.
/// </summary>
public sealed class CallIceSettingsTests
{
    [Fact]
    public void Stun_разбирается_и_Turn_не_считается_настроенным()
    {
        var settings = CallIceSettings.Parse(["stun:stun.example.org:3478"], out var rejected);

        Assert.Empty(rejected);
        Assert.Single(settings.Servers);
        Assert.False(settings.HasTurn);
    }

    [Fact]
    public void Turn_с_учётными_данными_считается_настроенным()
    {
        var settings = CallIceSettings.Parse(["turn:user:secret@turn.example.org:3478"], out var rejected);

        Assert.Empty(rejected);
        Assert.Single(settings.Servers);
        Assert.True(settings.HasTurn);
    }

    [Fact]
    public void Turns_считается_настроенным()
    {
        var settings = CallIceSettings.Parse(["turns:turn.example.org:5349"], out _);

        Assert.True(settings.HasTurn);
    }

    [Fact]
    public void Некорректные_адреса_отбрасываются()
    {
        var settings = CallIceSettings.Parse(
            ["http://example.org", "stun:без-порта", "пусто", "stun:stun.example.org:3478"],
            out var rejected);

        Assert.Equal(3, rejected.Count);
        Assert.Single(settings.Servers);
        Assert.Equal("stun:stun.example.org:3478", settings.Servers[0]);
    }

    [Fact]
    public void Конфигурация_ICE_собирается_из_настроек()
    {
        var settings = CallIceSettings.Parse(["stun:stun.example.org:3478", "turn:turn.example.org:3478"], out _);

        var configuration = CallIceConfiguration.Build(settings);

        Assert.Equal(2, configuration.iceServers.Count);
    }

    [Fact]
    public void Без_адресов_конфигурация_пустая()
    {
        var configuration = CallIceConfiguration.Build(CallIceSettings.Empty);

        Assert.Empty(configuration.iceServers);
    }
}
