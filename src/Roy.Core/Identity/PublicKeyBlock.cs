using System.Text.Json.Nodes;
using Roy.Core.Protocol;

namespace Roy.Core.Identity;

/// <summary>
/// Блок публичного ключа устройства (ID-02): отпечаток Ed25519 и ключ X25519.
/// Устройство показывает его в интерфейсе и в QR-коде; владелец вставляет блок
/// в состав авторов — без ключа X25519 переписку с автором не зашифровать (DM-02).
/// </summary>
public sealed record PublicKeyBlock(string Fingerprint, string X25519PublicKey)
{
    /// <summary>Вид блока в QR-коде и в тексте ключа.</summary>
    public const string Kind = "roy.identity.public";

    /// <summary>
    /// Текст блока для интерфейса и обмена: тот же вид, что у QR-кода на экране «Личность».
    /// </summary>
    public static string Describe(string fingerprint, byte[] x25519PublicKey)
    {
        ArgumentNullException.ThrowIfNull(x25519PublicKey);

        var payload = new JsonObject
        {
            ["v"] = ProtocolVersion.Current,
            ["kind"] = Kind,
            ["fingerprint"] = fingerprint,
            ["x25519"] = Convert.ToBase64String(x25519PublicKey),
        };

        return CanonicalJson.SerializeToString(payload);
    }

    /// <summary>
    /// Разбор блока: принимается полный блок из интерфейса. Один отпечаток без ключа
    /// X25519 не принимается — с таким автором переписка невозможна, и владелец
    /// должен знать об этом сразу, а не после попытки отправить сообщение.
    /// </summary>
    public static PublicKeyBlock? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();

        if (!trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            return null;
        }

        var payload = JsonRead.ParseObject(trimmed);
        if (payload is null)
        {
            return null;
        }

        var kind = JsonRead.String(payload, "kind");
        if (!string.IsNullOrEmpty(kind) && !string.Equals(kind, Kind, StringComparison.Ordinal))
        {
            return null;
        }

        var fingerprint = JsonRead.String(payload, "fingerprint");
        var x25519 = JsonRead.String(payload, "x25519");
        if (string.IsNullOrEmpty(fingerprint) || string.IsNullOrEmpty(x25519))
        {
            return null;
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(x25519);
        }
        catch (FormatException)
        {
            return null;
        }

        if (key.Length == 0)
        {
            return null;
        }

        // Ключ X25519 хранится в том же виде, что и в манифесте канала.
        return new PublicKeyBlock(fingerprint, KeyFingerprint.Create(key));
    }
}
