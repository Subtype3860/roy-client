using System.Text.Json.Nodes;
using Roy.Core.Channels;

namespace Roy.Core.Protocol;

/// <summary>
/// Манифест канала как подписанное событие типа channel.manifest (§5.11).
/// Подпись — Ed25519(roy-event-v1/channel.manifest || signed_bytes) (§5.3).
/// </summary>
public static class ManifestDocument
{
    /// <summary>Подписывает манифест ключом владельца и вычисляет идентификатор события.</summary>
    public static SignedEvent Sign(
        ChannelManifest manifest,
        IEd25519Signer signer,
        byte[] secretKey,
        byte[] publicKey)
    {
        var payload = manifest.BuildPayload();
        var signedBytes = CanonicalJson.Serialize(payload);
        var signature = signer.Sign(EventSigning.SigningInput(EventTypes.ChannelManifest, signedBytes), secretKey, publicKey);
        var id = EventId.Compute(SignatureDomain.EventIdDomain, signedBytes, signature);
        return new SignedEvent(payload, id, signature);
    }

    /// <summary>Восстанавливает манифест из подписанного события.</summary>
    public static ChannelManifest? Parse(SignedEvent evt) => ParsePayload(evt.Payload);

    /// <summary>Восстанавливает манифест из подписываемого представления.</summary>
    public static ChannelManifest? ParsePayload(JsonObject payload)
    {
        if (!string.Equals(JsonRead.String(payload, "type"), EventTypes.ChannelManifest, StringComparison.Ordinal))
        {
            return null;
        }

        if (payload["owner"] is not JsonObject owner)
        {
            return null;
        }

        var authors = new List<ManifestAuthor>();
        if (payload["authors"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is JsonObject author)
                {
                    authors.Add(new ManifestAuthor(
                        JsonRead.String(author, "ed25519"),
                        JsonRead.String(author, "x25519"),
                        JsonRead.String(author, "role", ManifestRoles.Author)));
                }
            }
        }

        // Без идентификатора канала манифест бессмысленен: такой не принимается (SC-03).
        if (string.IsNullOrEmpty(JsonRead.String(payload, "channel")))
        {
            return null;
        }

        // Метка времени приходит из сети: мусор в поле — отказ, а не исключение (SC-03).
        var createdAtText = JsonRead.String(payload, "createdAt");
        var createdAt = DateTimeOffset.UnixEpoch;
        if (!string.IsNullOrEmpty(createdAtText) && !Hashing.TryParseTimestamp(createdAtText, out createdAt))
        {
            return null;
        }

        return new ChannelManifest(
            JsonRead.String(payload, "channel"),
            JsonRead.Int(payload, "v", ProtocolVersion.Current),
            JsonRead.Int(payload, "epoch", 1),
            new ManifestOwner(
                JsonRead.String(owner, "ed25519"),
                JsonRead.String(owner, "x25519")),
            JsonRead.String(payload, "name"),
            JsonRead.String(payload, "description"),
            JsonRead.String(payload, "identiconSeed"),
            authors,
            JsonRead.String(payload, "posting", ChannelManifest.DefaultPostingPolicy),
            createdAt);
    }

    /// <summary>
    /// Проверка подписи манифеста ключом владельца, указанным в самом манифесте:
    /// манифест самодостаточен (§8.1).
    /// </summary>
    public static bool Verify(SignedEvent evt, IEd25519Signer signer, string ownerPublicKey)
    {
        byte[] key;
        try
        {
            key = Hashing.Base32Decode(InboundEventPolicy.StripKeyPrefix(ownerPublicKey));
        }
        catch (FormatException)
        {
            return false;
        }

        return EventSigning.Verify(evt, signer, key);
    }
}
