using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Calls;

namespace Roy.Core.Tests;

/// <summary>
/// Подпись сигналов звонка (CA-03): сигнал подписывается ключом устройства, а изменённый,
/// неподписанный или отправленный не из состава канала отбрасывается.
/// </summary>
public sealed class CallSignalAuthenticatorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "call-signal-" + Guid.NewGuid().ToString("N"));

    private readonly List<CallSignalFixture> _fixtures = [];

    public void Dispose()
    {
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
    public async Task Подписанный_сигнал_принимается()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = NewFixture("a");
        var b = NewFixture("b");

        var body = SignalBody("call-1");
        var envelope = await a.Authenticator.SignAsync("call-inbox-b", body, ct);

        var check = await b.Authenticator.VerifyAsync("call-inbox-b", envelope, ct);

        Assert.True(check.Accepted, check.Error);
        Assert.NotNull(check.Body);
        Assert.Equal("call-1", check.Body!["callId"]?.GetValue<string>());
    }

    [Fact]
    public async Task Изменённое_тело_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = NewFixture("a");
        var b = NewFixture("b");

        var envelope = await a.Authenticator.SignAsync("call-inbox-b", SignalBody("call-1"), ct);
        envelope[CallSignalEnvelope.SignalField]!["callId"] = "call-2";

        var check = await b.Authenticator.VerifyAsync("call-inbox-b", envelope, ct);

        Assert.False(check.Accepted);
    }

    [Fact]
    public async Task Неподписанный_сигнал_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var b = NewFixture("b");

        var check = await b.Authenticator.VerifyAsync(
            "call-inbox-b",
            new JsonObject { ["action"] = CallSignalParser.ActionOffer, ["callId"] = "call-1" },
            ct);

        Assert.False(check.Accepted);
    }

    [Fact]
    public async Task Сигнал_из_чужого_топика_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = NewFixture("a");
        var b = NewFixture("b");

        var envelope = await a.Authenticator.SignAsync("call-inbox-b", SignalBody("call-1"), ct);

        var check = await b.Authenticator.VerifyAsync("call-inbox-c", envelope, ct);

        Assert.False(check.Accepted);
    }

    [Fact]
    public async Task Отправитель_вне_состава_канала_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = NewFixture("a");
        var b = NewFixture("b");

        // У получателя есть канал, но в его составе другие ключи.
        await b.AddChannelAsync(
            "chan-test",
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(32),
            ct);

        var envelope = await a.Authenticator.SignAsync("call-inbox-b", SignalBody("call-1"), ct);

        var check = await b.Authenticator.VerifyAsync("call-inbox-b", envelope, ct);

        Assert.False(check.Accepted);
    }

    [Fact]
    public async Task Сигнал_от_пира_из_каталога_принимается()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = NewFixture("a");
        var b = NewFixture("b");

        // У получателя есть канал, но в его составе другие ключи.
        await b.AddChannelAsync(
            "chan-test",
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(32),
            ct);

        // Пир известен по каталогу собеседников: его сигналы принимаются (CA-03).
        await b.Peers.SavePeerAsync(
            new CallPeerInfo("peer-1", "Второй", string.Empty, string.Empty, DateTimeOffset.UtcNow),
            ct);

        var envelope = await a.Authenticator.SignAsync("call-inbox-b", SignalBody("call-1"), ct);

        var check = await b.Authenticator.VerifyAsync("call-inbox-b", envelope, ct, "peer-1");

        Assert.True(check.Accepted, check.Error);
    }

    [Fact]
    public async Task Сигнал_от_неизвестного_пира_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = NewFixture("a");
        var b = NewFixture("b");

        await b.AddChannelAsync(
            "chan-test",
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(32),
            ct);

        await b.Peers.SavePeerAsync(
            new CallPeerInfo("peer-1", "Второй", string.Empty, string.Empty, DateTimeOffset.UtcNow),
            ct);

        var envelope = await a.Authenticator.SignAsync("call-inbox-b", SignalBody("call-1"), ct);

        // Узел сети не совпадает с известным пиром: сигнал от постороннего (CA-03).
        var check = await b.Authenticator.VerifyAsync("call-inbox-b", envelope, ct, "peer-other");

        Assert.False(check.Accepted);
    }

    private CallSignalFixture NewFixture(string name)
    {
        var fixture = new CallSignalFixture(_root, name);
        _fixtures.Add(fixture);
        return fixture;
    }

    private static JsonObject SignalBody(string callId) => new()
    {
        ["action"] = CallSignalParser.ActionOffer,
        ["callId"] = callId,
        ["sdp"] = "v=0",
    };
}
