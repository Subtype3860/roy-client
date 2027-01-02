using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Roy.Core.Calls;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Media;
using Roy.Core.Protocol;

namespace Roy.Fuzzing;

/// <summary>
/// Цель фазера: разбор одного входа. Форма повторяет libFuzzer — на вход один
/// массив байт, а любое исключение означает находку. Возвращаемое значение —
/// принял ли разбор вход как годный.
/// </summary>
public sealed record FuzzTarget(string Name, Func<byte[], bool> Run);

/// <summary>
/// Цели разбора протокола (AC-13): CBOR, контейнеры WebM и WebP, JSON и текстовые
/// ссылки. Набор тот же, что и в тестах, поэтому стенд и тесты проверяют одно и то же.
/// </summary>
public static class FuzzTargets
{
    /// <summary>Все цели разбора.</summary>
    public static IReadOnlyList<FuzzTarget> All { get; } =
    [
        new(FuzzCorpus.ParserCbor, ParseCbor),
        new(FuzzCorpus.ParserWebm, ParseWebm),
        new(FuzzCorpus.ParserWebp, ParseWebp),
        new(FuzzCorpus.ParserJson, ParseJson),
        new(FuzzCorpus.ParserText, ParseText),
    ];

    /// <summary>Цель по имени; null — цель с таким именем не найдена.</summary>
    public static FuzzTarget? Find(string name)
        => All.FirstOrDefault(target => string.Equals(target.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>CBOR: значение, сегмент журнала, указатель и головы канала.</summary>
    private static bool ParseCbor(byte[] data)
    {
        var accepted = false;

        accepted |= Cbor.TryDecode(data, out _, out _);
        accepted |= JournalSegment.TryDecode(data, out _, out _);
        accepted |= SegmentPointer.TryDecode(data, out _, out _);
        accepted |= ChannelHeads.TryDecode(data, out _, out _);

        return accepted;
    }

    /// <summary>WebM: разбор контейнера и проверка профиля публикации.</summary>
    private static bool ParseWebm(byte[] data)
    {
        var demuxer = new WebmDemuxer();
        var accepted = false;

        if (demuxer.TryStart(data))
        {
            accepted = true;
            demuxer.Append(data);
            var timeline = demuxer.Build();

            foreach (var frame in timeline.Frames)
            {
                // Инвариант разбора: кадр лежит в файле, время неотрицательно.
                if (frame.Offset < 0 || frame.Length < 0 || frame.Offset + frame.Length > data.Length)
                {
                    throw new InvalidOperationException(
                        $"кадр вышел за пределы файла: смещение {frame.Offset}, длина {frame.Length}, файл {data.Length}");
                }

                if (frame.TimeMs < 0)
                {
                    throw new InvalidOperationException("отрицательное время кадра");
                }
            }
        }

        accepted |= MediaValidator.ValidateVideo(data).Accepted;
        accepted |= MediaValidator.ValidateVideoSource(data).Accepted;

        return accepted;
    }

    /// <summary>WebP: разбор RIFF и проверка профиля фото.</summary>
    private static bool ParseWebp(byte[] data)
    {
        var result = MediaValidator.ValidatePhoto(data);
        if (result.Accepted && (result.Width <= 0 || result.Height <= 0))
        {
            throw new InvalidOperationException("принято фото без размера");
        }

        return result.Accepted;
    }

    /// <summary>JSON: манифест, событие и сигналы звонка вместе с SDP.</summary>
    private static bool ParseJson(byte[] data)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(Encoding.UTF8.GetString(data));
        }
        catch (JsonException)
        {
            // Битый JSON — ожидаемый отказ, а не находка.
            return false;
        }

        if (node is not JsonObject payload)
        {
            return false;
        }

        var manifest = ManifestDocument.ParsePayload(payload);
        if (manifest is not null && (string.IsNullOrEmpty(manifest.Channel) || manifest.Epoch < 0))
        {
            throw new InvalidOperationException("принят манифест без канала");
        }

        var accepted = manifest is not null;
        accepted |= CallSignalCodec.TryReadOffer(payload, out _, out _);
        accepted |= CallSignalCodec.TryReadAnswer(payload, out _, out _);
        accepted |= CallSignalCodec.TryReadIce(payload, out _, out _);
        accepted |= CallSignalCodec.TryReadHangup(payload, out _, out _);
        accepted |= CallSignalCodec.TryReadEnded(payload, out _, out _);
        accepted |= CallSignalCodec.TryReadReject(payload, out _, out _);
        accepted |= CallSignalCodec.TryReadBusy(payload, out _, out _);
        accepted |= CallSignalParser.TryParse(payload) is not null;

        return accepted;
    }

    /// <summary>Ссылки и параметры: инвайт, перенос ключа, STUN и TURN.</summary>
    private static bool ParseText(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        var accepted = false;

        if (ChannelInvite.TryParse(text, out var invite, out _) && !string.IsNullOrEmpty(invite!.Channel))
        {
            accepted = true;
        }
        else if (ChannelInvite.TryParse(text, out _, out _))
        {
            throw new InvalidOperationException("принят инвайт без канала");
        }

        accepted |= IdentityTransfer.TryParseKeyUri(text, passphrase: null, out _, out _);
        accepted |= IdentityTransfer.TryParseSignatureUri(text, out _, out _, out _);
        CallIceSettings.Parse(text.Split('\n'), out _);

        return accepted;
    }
}
