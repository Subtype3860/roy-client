using System.Text.Json.Nodes;

namespace Roy.Core.Media;

/// <summary>
/// Предложение раздачи медиаобъекта: что и откуда можно взять (§5.7, §8.5).
/// Публикуется в сети вместе с событием поста и позволяет пиру запросить куски.
/// </summary>
public sealed record MediaOffer(
    string MediaId,
    string Infohash,
    string Sha256,
    long Size,
    int PieceLength,
    int PieceCount)
{
    public JsonObject ToJson() => new()
    {
        ["mediaId"] = MediaId,
        ["infohash"] = Infohash,
        ["sha256"] = Sha256,
        ["size"] = Size,
        ["pieceLength"] = PieceLength,
        ["pieceCount"] = PieceCount,
    };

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
            json["pieceCount"]?.GetValue<int>() ?? 0);
    }
}

/// <summary>Кусок медиаобъекта с хешем для проверки целостности (§4.4, AC-03).</summary>
public sealed record MediaPieceMessage(string MediaId, int Index, string Sha256, byte[] Data)
{
    public JsonObject ToJson() => new()
    {
        ["mediaId"] = MediaId,
        ["index"] = Index,
        ["sha256"] = Sha256,
        ["data"] = Convert.ToBase64String(Data),
    };

    public static MediaPieceMessage? FromJson(JsonObject? json)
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

        byte[] data;
        try
        {
            data = Convert.FromBase64String(json["data"]?.GetValue<string>() ?? string.Empty);
        }
        catch (FormatException)
        {
            return null;
        }

        return new MediaPieceMessage(
            mediaId,
            json["index"]?.GetValue<int>() ?? 0,
            json["sha256"]?.GetValue<string>() ?? string.Empty,
            data);
    }
}

/// <summary>Виды сообщений раздачи медиа.</summary>
public static class MediaMessageKinds
{
    /// <summary>Предложение раздачи: метаданные медиаобъекта.</summary>
    public const string Offer = "offer";

    /// <summary>Запрос куска у пира.</summary>
    public const string Request = "request";

    /// <summary>Кусок медиаобъекта с хешем.</summary>
    public const string Piece = "piece";
}
