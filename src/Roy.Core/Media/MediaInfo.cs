using System.Text.Json.Nodes;

namespace Roy.Core.Media;

public static class MediaKinds
{
    public const string Photo = "photo";
    public const string Video = "video";
}

public static class MediaCodecs
{
    /// <summary>Обязательный базовый профиль: VP9 + Opus (§5.7, MD-15).</summary>
    public const string VideoVp9 = "vp9";

    /// <summary>AV1 допускается только после подтверждения поддержки на всех P0-ОС (§5.7).</summary>
    public const string VideoAv1 = "av1";

    /// <summary>Аудиокодек базового профиля: Opus.</summary>
    public const string AudioOpus = "opus";
}

/// <summary>Файл в торренте: размер, корневой хеш кусков и хеши кусков (BEP 52).</summary>
public sealed record TorrentFileEntry(string Name, long Size, string PiecesRoot, string PieceLayer);

/// <summary>Подписанное описание медиаобъекта (§1.3, §7.3).</summary>
public sealed record TorrentMetainfo(
    int V,
    string Name,
    string Infohash,
    long PieceLength,
    string RootHash,
    IReadOnlyList<TorrentFileEntry> Files)
{
    public JsonObject ToJson() => new()
    {
        ["v"] = V,
        ["name"] = Name,
        ["infohash"] = Infohash,
        ["pieceLength"] = PieceLength,
        ["rootHash"] = RootHash,
        ["files"] = new JsonArray(Files.Select(f => (JsonNode?)new JsonObject
        {
            ["name"] = f.Name,
            ["size"] = f.Size,
            ["piecesRoot"] = f.PiecesRoot,
            ["pieceLayer"] = f.PieceLayer,
        }).ToArray()),
    };

    /// <summary>Читает описание раздачи из события: инфохэш и куски нужны для проверки файла.</summary>
    public static TorrentMetainfo? FromJson(JsonObject? json)
    {
        if (json is null)
        {
            return null;
        }

        var infohash = json["infohash"]?.GetValue<string>();
        if (string.IsNullOrEmpty(infohash))
        {
            return null;
        }

        var files = new List<TorrentFileEntry>();
        if (json["files"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is not JsonObject file)
                {
                    continue;
                }

                files.Add(new TorrentFileEntry(
                    file["name"]?.GetValue<string>() ?? string.Empty,
                    file["size"]?.GetValue<long>() ?? 0,
                    file["piecesRoot"]?.GetValue<string>() ?? string.Empty,
                    file["pieceLayer"]?.GetValue<string>() ?? string.Empty));
            }
        }

        return new TorrentMetainfo(
            json["v"]?.GetValue<int>() ?? 1,
            json["name"]?.GetValue<string>() ?? string.Empty,
            infohash,
            json["pieceLength"]?.GetValue<long>() ?? 0,
            json["rootHash"]?.GetValue<string>() ?? string.Empty,
            files);
    }
}

/// <summary>Вложение поста: фото или видео с превью, хешем и описанием раздачи.</summary>
public sealed record MediaAttachment(
    string Id,
    string Kind,
    string Mime,
    int Width,
    int Height,
    long DurationMs,
    long Size,
    string? VideoCodec,
    string? AudioCodec,
    TorrentMetainfo? Metainfo,
    string? Sha256,
    string? PreviewSha256,
    string? PreviewBase64)
{
    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["id"] = Id,
            ["kind"] = Kind,
            ["mime"] = Mime,
            ["width"] = Width,
            ["height"] = Height,
            ["size"] = Size,
        };

        if (DurationMs > 0)
        {
            json["durationMs"] = DurationMs;
        }

        if (VideoCodec is not null)
        {
            json["videoCodec"] = VideoCodec;
        }

        if (AudioCodec is not null)
        {
            json["audioCodec"] = AudioCodec;
        }

        if (Sha256 is not null)
        {
            json["sha256"] = Sha256;
        }

        if (Metainfo is not null)
        {
            json["metainfo"] = Metainfo.ToJson();
        }

        if (PreviewSha256 is not null)
        {
            json["previewSha256"] = PreviewSha256;
        }

        if (PreviewBase64 is not null)
        {
            // Превью — только WebP, без EXIF/XMP/ICC (§4.4).
            json["preview"] = PreviewBase64;
        }

        return json;
    }

    /// <summary>
    /// Вложения из события поста: фото и видео с описанием раздачи.
    /// Разбор подписанного события — до показа в ленте (FE-02).
    /// </summary>
    public static IReadOnlyList<MediaAttachment> FromEvent(JsonObject payload)
    {
        if (payload["media"] is not JsonArray array)
        {
            return [];
        }

        var result = new List<MediaAttachment>();

        foreach (var node in array)
        {
            if (node is not JsonObject item)
            {
                continue;
            }

            var attachment = FromJson(item);
            if (attachment is not null)
            {
                result.Add(attachment);
            }
        }

        return result;
    }

    /// <summary>
    /// Читает вложение из события поста: вид, размер, кодек и описание раздачи.
    /// Разбор подписанного события — до показа в ленте (FE-02).
    /// </summary>
    public static MediaAttachment? FromJson(JsonObject? json)
    {
        if (json is null)
        {
            return null;
        }

        var id = json["id"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        return new MediaAttachment(
            id,
            json["kind"]?.GetValue<string>() ?? MediaKinds.Photo,
            json["mime"]?.GetValue<string>() ?? string.Empty,
            json["width"]?.GetValue<int>() ?? 0,
            json["height"]?.GetValue<int>() ?? 0,
            json["durationMs"]?.GetValue<long>() ?? 0,
            json["size"]?.GetValue<long>() ?? 0,
            json["videoCodec"]?.GetValue<string>(),
            json["audioCodec"]?.GetValue<string>(),
            TorrentMetainfo.FromJson(json["metainfo"] as JsonObject),
            json["sha256"]?.GetValue<string>(),
            json["previewSha256"]?.GetValue<string>(),
            json["preview"]?.GetValue<string>());
    }
}
