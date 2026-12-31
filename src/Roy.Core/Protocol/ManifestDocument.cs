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
        if (!string.Equals(payload["type"]?.GetValue<string>(), EventTypes.ChannelManifest, StringComparison.Ordinal))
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
                        author["ed25519"]?.GetValue<string>() ?? string.Empty,
                        author["x25519"]?.GetValue<string>() ?? string.Empty,
                        author["role"]?.GetValue<string>() ?? ManifestRoles.Author));
                }
            }
        }

        return new ChannelManifest(
            payload["channel"]?.GetValue<string>() ?? string.Empty,
            payload["v"]?.GetValue<int>() ?? ProtocolVersion.Current,
            payload["epoch"]?.GetValue<int>() ?? 1,
            new ManifestOwner(
                owner["ed25519"]?.GetValue<string>() ?? string.Empty,
                owner["x25519"]?.GetValue<string>() ?? string.Empty),
            payload["name"]?.GetValue<string>() ?? string.Empty,
            payload["description"]?.GetValue<string>() ?? string.Empty,
            payload["identiconSeed"]?.GetValue<string>() ?? string.Empty,
            authors,
            payload["posting"]?.GetValue<string>() ?? ChannelManifest.DefaultPostingPolicy,
            Hashing.ParseTimestamp(payload["createdAt"]?.GetValue<string>() ?? "1970-01-01T00:00:00.000Z"));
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
