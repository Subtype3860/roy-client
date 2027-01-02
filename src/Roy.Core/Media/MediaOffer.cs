using System.Text.Json.Nodes;

namespace Roy.Core.Media;

/// <summary>
/// Предложение раздачи медиаобъекта: что и откуда можно взять (§5.7, §8.5).
/// Объявление расходится по сети libp2p, а сами куски передаёт протокол
/// BitTorrent v2: по топику идёт только адрес пира роя (§4.2).
/// </summary>
public sealed record MediaOffer(
    string MediaId,
    string Infohash,
    string Sha256,
    long Size,
    int PieceLength,
    int PieceCount,
    string? SwarmAddress = null)
{
    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["mediaId"] = MediaId,
            ["infohash"] = Infohash,
            ["sha256"] = Sha256,
            ["size"] = Size,
            ["pieceLength"] = PieceLength,
            ["pieceCount"] = PieceCount,
        };

        // Адрес пира роя: по нему забирается файл из раздачи (docs/PROTOCOL.md).
        if (!string.IsNullOrEmpty(SwarmAddress))
        {
            json["swarmAddress"] = SwarmAddress;
        }

        return json;
    }

    public static MediaOffer? FromJson(JsonObject? json)
    {
        if (json is null)
        {
            return null;
        }

        var mediaId = json["mediaId"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrEmpty(mediaId))
        {
            return null;
        }

        return new MediaOffer(
            mediaId,
            json["infohash"]?.GetValue<string>() ?? string.Empty,
            json["sha256"]?.GetValue<string>() ?? string.Empty,
            json["size"]?.GetValue<long>() ?? 0,
            json["pieceLength"]?.GetValue<int>() ?? 0,
            json["pieceCount"]?.GetValue<int>() ?? 0,
            json["swarmAddress"]?.GetValue<string>());
    }
}

/// <summary>Виды сообщений раздачи медиа.</summary>
public static class MediaMessageKinds
{
    /// <summary>Объявление раздачи: описание медиаобъекта и адрес пира роя.</summary>
    public const string Offer = "offer";

    /// <summary>
    /// Запрос объявления раздачи: читатель знает инфохэш файла из подписанного
    /// события, но не знает адрес пира — он спрашивает его у автора раздачи (§4.2).
    /// </summary>
    public const string Need = "need";
}

/// <summary>
/// Запрос объявления раздачи: читатель знает инфохэш файла из подписанного события,
/// но не знает адрес пира роя. Объявление может не дойти: сеть топика в этот момент
/// ещё не собралась, поэтому читатель повторяет запрос (§4.2, §8.5).
/// </summary>
public sealed record MediaNeed(string Infohash)
{
    public JsonObject ToJson()
    {
        return new JsonObject
        {
            ["infohash"] = Infohash,
        };
    }

    public static MediaNeed? FromJson(JsonObject? json)
    {
        if (json is null)
        {
            return null;
        }

        var infohash = json["infohash"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrEmpty(infohash))
        {
            return null;
        }

        return new MediaNeed(infohash);
    }
}
