using System.Text.Json.Nodes;
using Roy.Core.Calls;
using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Доменные правила звонка (§5.10): профиль кодеков, машина состояний и лимиты сигналов (§4.4).
/// </summary>
public sealed class CallDomainTests
{
    [Fact]
    public void Профиль_звонка_требует_vp9_и_opus()
    {
        Assert.True(CallCodecPolicy.IsAllowedVideoCodec("VP9"));
        Assert.True(CallCodecPolicy.IsAllowedVideoCodec("vp9"));
        Assert.True(CallCodecPolicy.IsAllowedAudioCodec("opus"));

        // AV1 выключен до подтверждения поддержки на всех P0-ОС (§5.7).
        Assert.False(CallCodecPolicy.IsAllowedVideoCodec("AV1"));
        Assert.False(CallCodecPolicy.IsAllowedVideoCodec("VP8"));
        Assert.False(CallCodecPolicy.IsAllowedVideoCodec("H264"));
        Assert.False(CallCodecPolicy.IsAllowedAudioCodec("PCMU"));
    }

    [Fact]
    public void Разрешение_звонка_ограничено_720p_и_30_fps()
    {
        var small = CallCodecPolicy.ProfileFor(640, 480, 30);
        Assert.True(small.Width <= CallCodecPolicy.StartWidth);
        Assert.Equal(30, small.FrameRate);

        var large = CallCodecPolicy.ProfileFor(1920, 1080, 60);
        Assert.Equal(CallCodecPolicy.MaxWidth, large.Width);
        Assert.Equal(CallCodecPolicy.MaxHeight, large.Height);
        Assert.Equal(CallCodecPolicy.MaxFrameRate, large.FrameRate);
    }

    [Fact]
    public void Машина_состояний_вызова_идёт_по_схеме_раздел_5_10()
    {
        var outgoing = new CallSession("call-1", outgoing: true);
        Assert.Equal(CallState.Idle, outgoing.State);
        Assert.True(outgoing.Ring());
        Assert.Equal(CallState.OutgoingRinging, outgoing.State);
        Assert.True(outgoing.Accept());
        Assert.True(outgoing.Connect());
        Assert.Equal(CallState.Active, outgoing.State);
        Assert.True(outgoing.Hangup());
        Assert.Equal(CallState.Ended, outgoing.State);
        Assert.True(outgoing.IsTerminal);

        // Из завершённого вызова переходов нет.
        Assert.False(outgoing.Connect());
        Assert.Equal(CallState.Ended, outgoing.State);
    }

    [Fact]
    public void Пропущенный_и_занятый_вызов_имеют_свои_состояния()
    {
        var incoming = new CallSession("call-2", outgoing: false);
        Assert.True(incoming.Ring());
        Assert.Equal(CallState.IncomingRinging, incoming.State);
        Assert.True(incoming.Miss());
        Assert.Equal(CallState.Missed, incoming.State);

        var busy = new CallSession("call-3", outgoing: false);
        Assert.True(busy.Ring());
        Assert.True(busy.Busy());
        Assert.Equal(CallState.Busy, busy.State);
    }

    [Fact]
    public void Сигналы_вызова_проверяются_по_лимитам_раздел_4_4()
    {
        var sdp = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\n";
        var offer = CallSignalCodec.ToJson(new CallOfferPayload("call-1", sdp));

        Assert.True(CallSignalCodec.TryReadOffer(offer, out var payload, out var error));
        Assert.Null(error);
        Assert.Equal("call-1", payload!.CallId);

        // SDP больше 64 КБ отклоняется (§4.4).
        var huge = CallSignalCodec.ToJson(new CallOfferPayload("call-1", new string('x', 70 * 1024)));
        Assert.False(CallSignalCodec.TryReadOffer(huge, out _, out var limitError));
        Assert.Contains("SDP", limitError!, StringComparison.Ordinal);

        // ICE-кандидат больше 2 КБ отклоняется (§4.4).
        var ice = CallSignalCodec.ToJson(new CallIcePayload("call-1", new string('y', 3 * 1024), "0"));
        Assert.False(CallSignalCodec.TryReadIce(ice, out _, out var iceError));
        Assert.Contains("ICE", iceError!, StringComparison.Ordinal);

        // Пустой и некорректный идентификатор отклоняются.
        Assert.False(CallSignalCodec.TryReadOffer(
            CallSignalCodec.ToJson(new CallOfferPayload(string.Empty, sdp)),
            out _,
            out var idError));
        Assert.Contains("идентификатор", idError!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Слот_соединения_звонка_различает_направления_медиа()
    {
        // Два слота на звонок: «a» — от вызывающего к вызываемому, «b» — обратно.
        Assert.Equal("a", CallSlots.ToCallee);
        Assert.Equal("b", CallSlots.ToCaller);
        Assert.Equal([CallSlots.ToCallee, CallSlots.ToCaller], CallSlots.All);

        Assert.True(CallSlots.IsValid("a"));
        Assert.True(CallSlots.IsValid("b"));
        Assert.False(CallSlots.IsValid("c"));
        Assert.False(CallSlots.IsValid(string.Empty));
        Assert.False(CallSlots.IsValid(null));
    }

    [Fact]
    public void Сигналы_звонка_несут_слот_соединения()
    {
        var sdp = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\n";

        // Слот проходит через разбор без потерь (§5.10).
        var offer = CallSignalCodec.ToJson(new CallOfferPayload("call-1", sdp, CallSlots.ToCaller));
        Assert.True(CallSignalCodec.TryReadOffer(offer, out var offerPayload, out var error));
        Assert.Null(error);
        Assert.Equal(CallSlots.ToCaller, offerPayload!.Slot);

        var answer = CallSignalCodec.ToJson(new CallAnswerPayload("call-1", sdp, CallSlots.ToCallee));
        Assert.True(CallSignalCodec.TryReadAnswer(answer, out var answerPayload, out _));
        Assert.Equal(CallSlots.ToCallee, answerPayload!.Slot);

        var ice = CallSignalCodec.ToJson(new CallIcePayload("call-1", "candidate:1 1 udp", "0", CallSlots.ToCaller));
        Assert.True(CallSignalCodec.TryReadIce(ice, out var icePayload, out _));
        Assert.Equal(CallSlots.ToCaller, icePayload!.Slot);

        // Неизвестный слот отбрасывается (§8.6).
        var bad = CallSignalCodec.ToJson(new CallOfferPayload("call-1", sdp, "c"));
        Assert.False(CallSignalCodec.TryReadOffer(bad, out _, out var slotError));
        Assert.Contains("слот", slotError!, StringComparison.OrdinalIgnoreCase);

        // Сигнал без слота остаётся совместимым: подставляется первый слот.
        var legacy = CallSignalCodec.ToJson(new CallOfferPayload("call-1", sdp));
        Assert.True(CallSignalCodec.TryReadOffer(legacy, out var legacyPayload, out _));
        Assert.Equal(CallSlots.ToCallee, legacyPayload!.Slot);
    }

    [Fact]
    public void Файл_WebM_с_профилем_vp9_opus_проходит_валидацию()
    {
        var writer = new WebmWriter(854, 480, 30);

        // Кадры VP9: содержимое для проверки контейнера не декодируется.
        writer.WriteVideoFrame(new byte[512], 0, isKeyFrame: true);
        writer.WriteVideoFrame(new byte[256], 33, isKeyFrame: false);
        writer.WriteVideoFrame(new byte[256], 66, isKeyFrame: false);
        writer.WriteAudioPacket(new byte[120], 0);
        writer.WriteAudioPacket(new byte[120], 20);

        var file = writer.ToArray();

        var validation = MediaValidator.ValidateVideo(file);
        Assert.True(validation.Accepted, validation.Error);
        Assert.Equal("vp9", validation.VideoCodec);
        Assert.Equal("opus", validation.AudioCodec);
        Assert.Equal(854, validation.Width);
        Assert.Equal(480, validation.Height);

        // Частота кадров берётся из DefaultDuration дорожки.
        Assert.True(WebMFormat.TryRead(file, out var info));
        Assert.InRange(info.FrameRate, 29.0, 30.0);
    }

    [Fact]
    public void WebM_без_аудиодорожки_тоже_проходит_проверку()
    {
        var writer = new WebmWriter(1280, 720, 30);
        writer.WriteVideoFrame(new byte[128], 0, isKeyFrame: true);

        var validation = MediaValidator.ValidateVideo(writer.ToArray());

        Assert.True(validation.Accepted, validation.Error);
        Assert.Equal("vp9", validation.VideoCodec);
        Assert.Null(validation.AudioCodec);
    }

    [Fact]
    public void Сигналы_завершения_разбираются_и_проверяются()
    {
        var hangup = CallSignalCodec.ToJson(new CallHangupPayload("call-7", "media-finished"));

        Assert.True(CallSignalCodec.TryReadHangup(hangup, out var payload, out var error));
        Assert.Null(error);
        Assert.Equal("call-7", payload!.CallId);
        Assert.Equal("media-finished", payload.Reason);

        var ended = CallSignalCodec.ToJson(new CallEndedPayload("call-7"));

        Assert.True(CallSignalCodec.TryReadEnded(ended, out var endPayload, out var endError));
        Assert.Null(endError);
        Assert.Equal("call-7", endPayload!.CallId);

        // Причина длиннее 64 символов отклоняется (§5.10).
        Assert.False(CallSignalCodec.TryReadHangup(
            CallSignalCodec.ToJson(new CallHangupPayload("call-7", new string('r', 65))),
            out _,
            out var reasonError));
        Assert.Contains("Причина", reasonError!, StringComparison.Ordinal);

        // Управляющие символы в причине не допускаются.
        Assert.False(CallSignalCodec.TryReadHangup(
            CallSignalCodec.ToJson(new CallHangupPayload("call-7", "медиа\nзавершено")),
            out _,
            out var controlError));
        Assert.Contains("управляющие", controlError!, StringComparison.OrdinalIgnoreCase);

        // Сигнал без идентификатора вызова отклоняется.
        Assert.False(CallSignalCodec.TryReadEnded(
            CallSignalCodec.ToJson(new CallEndedPayload(string.Empty)),
            out _,
            out var idError));
        Assert.Contains("идентификатор", idError!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Разбор_сигнала_завершения_в_протоколе()
    {
        var hangup = CallSignalParser.TryParse(CallSignalCodec.ToJson(new CallHangupPayload("call-8", "причина")));
        Assert.IsType<CallHangupSignal>(hangup);

        var ended = CallSignalParser.TryParse(CallSignalCodec.ToJson(new CallEndedPayload("call-8")));
        Assert.IsType<CallEndedSignal>(ended);

        // Неизвестное действие отбрасывается (§8.6).
        Assert.Null(CallSignalParser.TryParse(new System.Text.Json.Nodes.JsonObject
        {
            ["action"] = "что-то",
            ["callId"] = "call-8",
        }));
    }

    [Fact]
    public void Завершение_звонка_фиксирует_источник()
    {
        var local = new CallSession("call-9", outgoing: true);
        Assert.True(local.Ring());
        Assert.True(local.Accept());
        Assert.True(local.Connect());
        Assert.True(local.Hangup());
        Assert.Equal(CallState.Ended, local.State);
        Assert.Equal(CallTermination.Local, local.Termination);

        // Из завершённого звонка переходов нет.
        Assert.False(local.RemoteHangup());
        Assert.Equal(CallTermination.Local, local.Termination);

        var remote = new CallSession("call-10", outgoing: false);
        Assert.True(remote.Ring());
        Assert.True(remote.Accept());
        Assert.True(remote.Connect());

        // Собеседник завершил звонок: состояние ended, источник — удалённый (§5.10).
        Assert.True(remote.RemoteHangup());
        Assert.Equal(CallState.Ended, remote.State);
        Assert.Equal(CallTermination.Remote, remote.Termination);

        // Подтверждение завершения идемпотентно.
        Assert.True(remote.ConfirmEnded());
        Assert.Equal(CallState.Ended, remote.State);
    }

    [Fact]
    public void Подтверждение_завершения_закрывает_активный_звонок()
    {
        var session = new CallSession("call-11", outgoing: false);
        Assert.True(session.Ring());
        Assert.True(session.Accept());
        Assert.True(session.Connect());

        // Звонок закрывается подтверждением собеседника, без локального завершения.
        Assert.True(session.ConfirmEnded());
        Assert.Equal(CallState.Ended, session.State);
        Assert.True(session.IsTerminal);
    }

    [Fact]
    public void Сигналы_отказа_и_занятости_разбираются_и_проверяются()
    {
        var reject = CallSignalCodec.ToJson(new CallRejectPayload("call-12", "не сейчас"));

        Assert.True(CallSignalCodec.TryReadReject(reject, out var rejectPayload, out var error));
        Assert.Null(error);
        Assert.Equal("call-12", rejectPayload!.CallId);
        Assert.Equal("не сейчас", rejectPayload.Reason);

        var busy = CallSignalCodec.ToJson(new CallBusyPayload("call-12", "занят"));

        Assert.True(CallSignalCodec.TryReadBusy(busy, out var busyPayload, out var busyError));
        Assert.Null(busyError);
        Assert.Equal("занят", busyPayload!.Reason);

        // Причина длиннее 64 символов отклоняется (§5.10).
        Assert.False(CallSignalCodec.TryReadBusy(
            CallSignalCodec.ToJson(new CallBusyPayload("call-12", new string('b', 65))),
            out _,
            out var limitError));
        Assert.Contains("Причина", limitError!, StringComparison.Ordinal);

        // Разбор в протоколе: действия отказа и занятости (§5.11).
        Assert.IsType<CallRejectSignal>(CallSignalParser.TryParse(reject));
        Assert.IsType<CallBusySignal>(CallSignalParser.TryParse(busy));
    }

    [Fact]
    public void Отказ_и_занятость_переводят_вызов_в_терминальное_состояние()
    {
        // Вызываемый отклоняет вызов (§5.10).
        var callee = new CallSession("call-13", outgoing: false);
        Assert.True(callee.Ring());
        Assert.Equal(CallState.IncomingRinging, callee.State);
        Assert.True(callee.Reject());
        Assert.Equal(CallState.Rejected, callee.State);
        Assert.Equal(CallTermination.Local, callee.Termination);
        Assert.True(callee.IsTerminal);

        // Вызывающий получает отказ и завершает вызов.
        var caller = new CallSession("call-13", outgoing: true);
        Assert.True(caller.Ring());
        Assert.True(caller.RemoteReject());
        Assert.Equal(CallState.Rejected, caller.State);
        Assert.Equal(CallTermination.Remote, caller.Termination);

        // Вызываемый занят (§5.10).
        var busy = new CallSession("call-14", outgoing: false);
        Assert.True(busy.Ring());
        Assert.True(busy.Busy());
        Assert.Equal(CallState.Busy, busy.State);
        Assert.Equal(CallTermination.Local, busy.Termination);

        var callerBusy = new CallSession("call-14", outgoing: true);
        Assert.True(callerBusy.Ring());
        Assert.True(callerBusy.RemoteBusy());
        Assert.Equal(CallState.Busy, callerBusy.State);
        Assert.Equal(CallTermination.Remote, callerBusy.Termination);
        Assert.True(callerBusy.IsTerminal);
    }

    [Fact]
    public void Неответный_вызов_завершённый_собеседником_считается_пропущенным()
    {
        // Вызов не принят, вызывающий завершил его: это пропущенный звонок (CA-06).
        var incoming = new CallSession("call-missed", outgoing: false);
        Assert.True(incoming.Ring());
        Assert.True(incoming.RemoteHangup());
        Assert.Equal(CallState.Missed, incoming.State);
        Assert.Equal(CallTermination.Remote, incoming.Termination);

        // То же по подтверждению завершения: звонок закончился, разговора не было.
        var confirmed = new CallSession("call-missed-2", outgoing: false);
        Assert.True(confirmed.Ring());
        Assert.True(confirmed.ConfirmEnded());
        Assert.Equal(CallState.Missed, confirmed.State);

        // Принятый звонок завершается как обычно.
        var accepted = new CallSession("call-answered", outgoing: false);
        Assert.True(accepted.Ring());
        Assert.True(accepted.Accept());
        Assert.True(accepted.Connect());
        Assert.True(accepted.RemoteHangup());
        Assert.Equal(CallState.Ended, accepted.State);
    }
}
