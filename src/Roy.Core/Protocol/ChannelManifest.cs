using System.Text.Json.Nodes;

namespace Roy.Core.Protocol;

public sealed record ManifestOwner(string Ed25519PublicKey, string X25519PublicKey);

/// <summary>
/// Обложка канала: отдельное событие channel.cover (§5.11, экран 06).
/// В событии лежит описание раздачи файла обложки — сам файл передаётся только по P2P.
/// </summary>
public sealed record ChannelCover(
    string ChannelId,
    string EventId,
    string AttachmentJson,
    DateTimeOffset CreatedAt);

public sealed record ManifestAuthor(string Ed25519PublicKey, string X25519PublicKey, string Role);

public static class ManifestRoles
{
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string Author = "author";
}

/// <summary>
/// Подписанный манифест канала (§5.4, §7.4). Манифест — событие типа channel.manifest (§5.11),
/// поэтому подписываемое представление содержит общие поля конверта события и тело манифеста.
/// </summary>
public sealed record ChannelManifest(
    string Channel,
    int V,
    int Epoch,
    ManifestOwner Owner,
    string Name,
    string Description,
    string IdenticonSeed,
    IReadOnlyList<ManifestAuthor> Authors,
    string Posting,
    DateTimeOffset CreatedAt)
{
    public const string DefaultPostingPolicy = "authors-only";

    /// <summary>Префикс ключа DHT для манифеста канала (§8.2, шаг 0).</summary>
    public const string ManifestKeyPrefix = "roy-manifest-v1/";

    /// <summary>
    /// Ключ DHT манифеста канала: по нему пиры находят провайдера манифеста,
    /// а значение лежит в хранилище значений DHT (§8.2, шаг 0).
    /// </summary>
    public static string ManifestKey(string channelId) => ManifestKeyPrefix + channelId;

    /// <summary>
    /// Подписываемое представление манифеста: конверт события channel.manifest плюс тело.
    /// Домен подписи — roy-event-v1/channel.manifest (§5.3).
    /// </summary>
    public JsonObject BuildPayload()
    {
        var authors = new JsonArray();
        foreach (var author in Authors)
        {
            authors.Add(new JsonObject
            {
                ["ed25519"] = author.Ed25519PublicKey,
                ["x25519"] = author.X25519PublicKey,
                ["role"] = author.Role,
            });
        }

        return new JsonObject
        {
            ["v"] = V,
            ["type"] = EventTypes.ChannelManifest,
            ["channel"] = Channel,
            ["author"] = Owner.Ed25519PublicKey,
            ["epoch"] = Epoch,
            ["lamport"] = Epoch,
            ["parents"] = new JsonArray(),
            ["createdAt"] = Hashing.FormatTimestamp(CreatedAt),
            ["owner"] = new JsonObject
            {
                ["ed25519"] = Owner.Ed25519PublicKey,
                ["x25519"] = Owner.X25519PublicKey,
            },
            ["name"] = Name,
            ["description"] = Description,
            ["identiconSeed"] = IdenticonSeed,
            ["authors"] = authors,
            ["posting"] = Posting,
        };
    }

    /// <summary>Роль автора по его публичному ключу; null — автор не входит в состав.</summary>
    public string? RoleOf(string ed25519PublicKey)
        => Authors.FirstOrDefault(a => string.Equals(a.Ed25519PublicKey, ed25519PublicKey, StringComparison.Ordinal))?.Role;

    /// <summary>Является ли указанный ключ владельцем канала.</summary>
    public bool IsOwnerKey(string ed25519PublicKey)
        => string.Equals(Owner.Ed25519PublicKey, ed25519PublicKey, StringComparison.Ordinal);
}
