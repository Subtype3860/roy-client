using System.Text;
using System.Text.Json.Nodes;
using Roy.Core.Protocol;

namespace Roy.Core.Calls;

/// <summary>
/// Конверт сигнала звонка: тело сигнала, открытый ключ подписанта и подпись Ed25519 (CA-03).
/// Подписывается каноническое представление тела вместе с топиком сигнала: сигнал нельзя
/// изменить ни на байт и нельзя перенести в другой диалог (§5.10).
/// </summary>
public static class CallSignalEnvelope
{
    /// <summary>Домен подписи сигналов звонка.</summary>
    public const string Domain = "roy-call-signal-v1";

    public const string SignalField = "signal";

    public const string SignerField = "signer";

    public const string SignatureField = "sig";

    /// <summary>Ключ в формате манифеста: «ed25519:» + Base32.</summary>
    public static string KeyText(ReadOnlySpan<byte> ed25519PublicKey)
        => "ed25519:" + Hashing.Base32(ed25519PublicKey);

    /// <summary>Подписываемые байты: домен, топик сигнала и каноническое тело.</summary>
    public static byte[] SignedBytes(string topic, JsonObject body)
    {
        var domain = Encoding.UTF8.GetBytes(Domain);
        var topicBytes = Encoding.UTF8.GetBytes(topic);
        var bodyBytes = CanonicalJson.Serialize(body);
        var buffer = new byte[domain.Length + topicBytes.Length + bodyBytes.Length];
        domain.CopyTo(buffer, 0);
        topicBytes.CopyTo(buffer, domain.Length);
        bodyBytes.CopyTo(buffer, domain.Length + topicBytes.Length);
        return buffer;
    }

    /// <summary>Собирает конверт: тело сигнала, ключ подписанта и подпись.</summary>
    public static JsonObject Wrap(JsonObject body, string topic, byte[] signerPublicKey, IEd25519Signer signer, byte[] secretKey)
    {
        var signature = signer.Sign(SignedBytes(topic, body), secretKey, signerPublicKey);

        return new JsonObject
        {
            [SignalField] = body.DeepClone(),
            [SignerField] = KeyText(signerPublicKey),
            [SignatureField] = Convert.ToBase64String(signature),
        };
    }

    /// <summary>Проверяет конверт по открытому ключу подписанта и возвращает тело сигнала.</summary>
    public static bool TryUnwrap(JsonObject envelope, string topic, byte[] signerPublicKey, IEd25519Signer signer, out JsonObject? body, out string? error)
    {
        body = null;
        error = null;

        if (envelope[SignalField] is not JsonObject signal)
        {
            error = "Конверт сигнала звонка без тела.";
            return false;
        }

        var signatureText = envelope[SignatureField]?.GetValue<string>();
        if (string.IsNullOrEmpty(signatureText))
        {
            error = "Сигнал звонка не подписан (CA-03).";
            return false;
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(signatureText);
        }
        catch (FormatException)
        {
            error = "Подпись сигнала звонка повреждена.";
            return false;
        }

        if (!signer.Verify(signature, SignedBytes(topic, signal), signerPublicKey))
        {
            error = "Подпись сигнала звонка не верна (CA-03).";
            return false;
        }

        body = signal;
        return true;
    }

    /// <summary>Открытый ключ подписанта из конверта; null — подписанта нет.</summary>
    public static byte[]? SignerKey(JsonObject envelope)
    {
        var keyText = envelope[SignerField]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(keyText))
        {
            return null;
        }

        try
        {
            var body = keyText.StartsWith("ed25519:", StringComparison.Ordinal) ? keyText["ed25519:".Length..] : keyText;
            return Hashing.Base32Decode(body);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
