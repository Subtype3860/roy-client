using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Roy.Core.Protocol;

public static class ProtocolVersion
{
    public const int Current = 1;
}

/// <summary>Реестр типов событий версии 1 (§5.11).</summary>
public static class EventTypes
{
    public const string ChannelManifest = "channel.manifest";
    public const string ChannelCover = "channel.cover";
    public const string KeyRotate = "key.rotate";
    public const string PostCreate = "post.create";
    public const string PostComment = "post.comment";
    public const string PostTombstone = "post.tombstone";
    public const string MediaMetainfo = "media.metainfo";
    public const string DmEnvelope = "dm.envelope";
    public const string DmAck = "dm.ack";
    public const string CallOffer = "call.offer";
    public const string CallAnswer = "call.answer";
    public const string CallIce = "call.ice";
    public const string CallReject = "call.reject";
    public const string CallBusy = "call.busy";
    public const string CallHangup = "call.hangup";
    public const string CallEnded = "call.ended";

    /// <summary>
    /// Активация одноразового приглашения автора (AU-03). Тип не входит в реестр §5.11,
    /// поэтому принимается, хранится и ретранслируется, но не отображается как неизвестный.
    /// </summary>
    public const string AuthorInviteActivation = "channel.author.invite";

    public static IReadOnlyList<string> All { get; } =
    [
        ChannelManifest, ChannelCover, KeyRotate, PostCreate, PostComment, PostTombstone,
        MediaMetainfo, DmEnvelope, DmAck,
        CallOffer, CallAnswer, CallIce, CallReject, CallBusy, CallHangup, CallEnded
    ];

    /// <summary>Известен ли тип реестру: неизвестный тип принимается и хранится, но не отображается (§5.11).</summary>
    public static bool IsKnown(string type) => All.Contains(type, StringComparer.Ordinal);
}

/// <summary>Домены подписи и вычисления идентификатора (§5.3).</summary>
public static class SignatureDomain
{
    public const string EventIdDomain = "roy-event-v1";
    public const string ChannelIdDomain = "roy-channel-v1";
    public const string InviteDomain = "roy-invite-v1";

    /// <summary>Домен подписи разделяет типы событий: roy-event-v1/&lt;type&gt;.</summary>
    public static string ForEvent(string eventType) => EventIdDomain + "/" + eventType;
}

public interface IEd25519Signer
{
    byte[] Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> publicKey);

    bool Verify(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message, ReadOnlySpan<byte> publicKey);
}

/// <summary>Событие журнала канала: общие поля конверта плюс полезная нагрузка типа.</summary>
public sealed class ChannelEvent
{
    public int V { get; init; } = ProtocolVersion.Current;

    public string Id { get; init; } = string.Empty;

    public string Type { get; init; } = string.Empty;

    public string Channel { get; init; } = string.Empty;

    public string Author { get; init; } = string.Empty;

    public int Epoch { get; init; }

    public long Lamport { get; init; }

    public IReadOnlyList<string> Parents { get; init; } = [];

    public DateTimeOffset CreatedAt { get; init; }

    public JsonObject Body { get; init; } = new();

    /// <summary>Подписываемое представление: все поля события, кроме id и sig.</summary>
    public JsonObject BuildPayload()
    {
        var payload = new JsonObject();
        foreach (var property in Body)
        {
            payload[property.Key] = property.Value?.DeepClone();
        }

        payload["v"] = V;
        payload["type"] = Type;
        payload["channel"] = Channel;
        payload["author"] = Author;
        payload["epoch"] = Epoch;
        payload["lamport"] = Lamport;
        payload["parents"] = new JsonArray(Parents.Select(p => (JsonNode?)p).ToArray());
        payload["createdAt"] = Hashing.FormatTimestamp(CreatedAt);
        return payload;
    }
}

/// <summary>Подписанное событие: подписываемое представление, идентификатор и подпись.</summary>
public sealed record SignedEvent(JsonObject Payload, string Id, byte[] Signature)
{
    public string Type => ReadString(Payload, "type");

    public string Channel => ReadString(Payload, "channel");

    public string Author => ReadString(Payload, "author");

    public int Epoch => ReadInt(Payload, "epoch");

    /// <summary>signed_bytes = canonical(event без id и sig) (§5.3).</summary>
    public byte[] SignedBytes => CanonicalJson.Serialize(Payload);

    /// <summary>Подписываемое представление с доменом типа: Ed25519(domain || signed_bytes).</summary>
    public byte[] SigningInput => EventSigning.SigningInput(Type, SignedBytes);

    public JsonObject ToJson()
    {
        var json = (JsonObject)Payload.DeepClone();
        json["id"] = Id;
        json["sig"] = "ed25519:" + Convert.ToBase64String(Signature);
        return json;
    }

    /// <summary>
    /// Разбор события из сети: поля id и sig не входят в подписываемое представление,
    /// поэтому перед проверкой они удаляются из канонизируемого объекта.
    /// </summary>
    public static bool TryFromWire(JsonObject json, out SignedEvent? evt, out string? error)
    {
        evt = null;
        error = null;

        if (!TryReadString(json, "id", out var id) || string.IsNullOrEmpty(id))
        {
            error = "missing-id";
            return false;
        }

        if (!TryReadString(json, "sig", out var sig) || string.IsNullOrEmpty(sig))
        {
            error = "missing-sig";
            return false;
        }

        var body = sig.StartsWith("ed25519:", StringComparison.Ordinal) ? sig["ed25519:".Length..] : sig;
        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(body);
        }
        catch (FormatException)
        {
            error = "invalid-sig-encoding";
            return false;
        }

        var payload = (JsonObject)json.DeepClone();
        payload.Remove("id");
        payload.Remove("sig");

        evt = new SignedEvent(payload, id, signature);
        return true;
    }

    private static string ReadString(JsonObject obj, string key)
        => TryReadString(obj, key, out var value) ? value : string.Empty;

    private static int ReadInt(JsonObject obj, string key)
        => TryReadInt(obj, key, out var value) ? value : 0;

    private static bool TryReadString(JsonObject obj, string key, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return false;
        }

        if (node.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }

        value = node.GetValue<string>();
        return true;
    }

    private static bool TryReadInt(JsonObject obj, string key, out int value)
    {
        value = 0;
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return false;
        }

        if (node.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        value = node.GetValue<int>();
        return true;
    }
}

public static class EventId
{
    public const string Prefix = "sha256:";

    /// <summary>id = SHA-256(domain_id || signed_bytes || sig) (§5.3).</summary>
    public static string Compute(string domainId, ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature)
    {
        var domain = Encoding.UTF8.GetBytes(domainId);
        var buffer = new byte[domain.Length + signedBytes.Length + signature.Length];
        domain.CopyTo(buffer, 0);
        signedBytes.CopyTo(buffer.AsSpan(domain.Length));
        signature.CopyTo(buffer.AsSpan(domain.Length + signedBytes.Length));
        return Prefix + Hashing.Sha256Hex(buffer);
    }
}

public static class EventSigning
{
    /// <summary>Подписываемое представление с доменом типа: domain || signed_bytes (§5.3).</summary>
    public static byte[] SigningInput(string eventType, ReadOnlySpan<byte> signedBytes)
    {
        var domain = Encoding.UTF8.GetBytes(SignatureDomain.ForEvent(eventType));
        var buffer = new byte[domain.Length + signedBytes.Length];
        domain.CopyTo(buffer, 0);
        signedBytes.CopyTo(buffer.AsSpan(domain.Length));
        return buffer;
    }

    /// <summary>Подписывает событие и вычисляет его идентификатор.</summary>
    public static SignedEvent Sign(ChannelEvent evt, IEd25519Signer signer, byte[] secretKey, byte[] publicKey)
    {
        var payload = evt.BuildPayload();
        var signedBytes = CanonicalJson.Serialize(payload);
        var signature = signer.Sign(SigningInput(evt.Type, signedBytes), secretKey, publicKey);
        var id = EventId.Compute(SignatureDomain.EventIdDomain, signedBytes, signature);
        return new SignedEvent(payload, id, signature);
    }

    public static bool Verify(SignedEvent evt, IEd25519Signer signer, byte[] publicKey)
        => signer.Verify(evt.Signature, evt.SigningInput, publicKey);
}
