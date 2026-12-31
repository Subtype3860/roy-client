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
}
