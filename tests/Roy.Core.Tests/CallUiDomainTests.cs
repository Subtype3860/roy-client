using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Calls;

namespace Roy.Core.Tests;

/// <summary>
/// Домен звонка 1:1 (§5.10, CA-01, CA-03): топики сигналинга, виды медиа,
/// поля сигналов и проверка недоверенного ввода (§8.6).
/// </summary>
public sealed class CallUiDomainTests
{
    [Fact]
    public void Топик_входящих_зовонков_адресуется_по_идентификатору_пира()
    {
        Assert.Equal("call-inbox-12D3KooWabc", CallTopic.Inbox("12D3KooWabc"));
        Assert.True(CallTopic.IsInbox(CallTopic.Inbox("12D3KooWabc")));
        Assert.False(CallTopic.IsInbox("my-channel"));
    }

    [Fact]
    public void Идентификатор_пира_берётся_из_мультиадреса()
    {
        Assert.Equal(
            "12D3KooWabc",
            CallTopic.PeerIdOf("/ip4/127.0.0.1/tcp/9000/p2p/12D3KooWabc"));

        Assert.Equal(string.Empty, CallTopic.PeerIdOf("/ip4/127.0.0.1/tcp/9000"));
        Assert.Equal(string.Empty, CallTopic.PeerIdOf(null));
    }

    [Fact]
    public void Вид_медиа_в_звонке_две_значимые_величины()
    {
        Assert.True(CallMediaKinds.IsValid(CallMediaKinds.Video));
        Assert.True(CallMediaKinds.IsValid(CallMediaKinds.Audio));
        Assert.False(CallMediaKinds.IsValid("screen"));

        Assert.True(CallMediaKinds.HasVideo(CallMediaKinds.Video));
        Assert.False(CallMediaKinds.HasVideo(CallMediaKinds.Audio));
        Assert.Equal(CallMediaKinds.Audio, CallMediaKinds.Normalize("unknown"));
    }

    [Fact]
    public void Предложение_звонка_несёт_отправителя_получателя_и_адрес()
    {
        var payload = new CallOfferPayload(
            "call-1",
            "v=0",
            CallSlots.ToCallee,
            "12D3KooWabc",
            "12D3KooWdef",
            CallMediaKinds.Video,
            "/ip4/127.0.0.1/tcp/9000/p2p/12D3KooWabc");

        var json = CallSignalCodec.ToJson(payload);

        Assert.True(CallSignalCodec.TryReadOffer(json, out var read, out var error), error);
        Assert.NotNull(read);
        Assert.Equal("12D3KooWabc", read!.From);
        Assert.Equal("12D3KooWdef", read.To);
        Assert.Equal(CallMediaKinds.Video, read.Media);
        Assert.Equal("/ip4/127.0.0.1/tcp/9000/p2p/12D3KooWabc", read.Address);
        Assert.Equal(CallSlots.ToCallee, read.Slot);
    }

    [Fact]
    public void Ответ_звонка_несёт_согласованный_вид_медиа()
    {
        var json = CallSignalCodec.ToJson(
            new CallAnswerPayload("call-1", "v=0", CallSlots.ToCaller, CallMediaKinds.Audio));

        Assert.True(CallSignalCodec.TryReadAnswer(json, out var read, out var error), error);
        Assert.NotNull(read);
        Assert.Equal(CallMediaKinds.Audio, read!.Media);
        Assert.Equal(CallSlots.ToCaller, read.Slot);
    }

    [Fact]
    public void Неизвестный_вид_медиа_и_посторонний_отправитель_отклоняются()
    {
        var body = new JsonObject
        {
            ["action"] = CallSignalParser.ActionOffer,
            ["callId"] = "call-1",
            ["sdp"] = "v=0",
            ["media"] = "screen",
        };

        Assert.False(CallSignalCodec.TryReadOffer(body, out _, out var error));
        Assert.NotNull(error);

        var badPeer = new JsonObject
        {
            ["action"] = CallSignalParser.ActionOffer,
            ["callId"] = "call-1",
            ["sdp"] = "v=0",
            ["from"] = "пир с пробелом",
        };

        Assert.False(CallSignalCodec.TryReadOffer(badPeer, out _, out error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Сигнал_без_новых_полей_остаётся_совместимым()
    {
        // Старый сигнал: только идентификатор, SDP и слот (§5.11: неизвестные поля игнорируются).
        var body = new JsonObject
        {
            ["action"] = CallSignalParser.ActionOffer,
            ["callId"] = "call-1",
            ["sdp"] = "v=0",
        };

        Assert.True(CallSignalCodec.TryReadOffer(body, out var read, out _));
        Assert.NotNull(read);
        Assert.Equal(CallSlots.ToCallee, read!.Slot);
        Assert.Equal(CallMediaKinds.Video, read.Media);
        Assert.Equal(string.Empty, read.From);
    }

    [Fact]
    public void Журнал_звонков_показывает_направление_вид_и_длительность()
    {
        var entry = new CallHistoryEntry(
            "call-1",
            Outgoing: true,
            CallMediaKinds.Video,
            42,
            "Ended",
            "Собеседник",
            DateTimeOffset.UtcNow);

        Assert.Contains("Исходящий", entry.Summary, StringComparison.Ordinal);
        Assert.Contains("видео", entry.Summary, StringComparison.Ordinal);
        Assert.Contains("42 с", entry.Summary, StringComparison.Ordinal);
        Assert.Matches("^\\d{2}:\\d{2}$", entry.TimeText);
    }
}
