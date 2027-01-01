using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Roy.Core.Protocol;

namespace Roy.Core.Identity;

/// <summary>Часть 1 переноса личности: ключи устройства (ID-05).</summary>
public sealed record IdentityKeyPart(
    int V,
    string ChannelId,
    string Fingerprint,
    byte[] Ed25519PublicKey,
    byte[] X25519PublicKey,
    byte[] Ed25519SecretKey,
    byte[] X25519SecretKey,
    DateTimeOffset CreatedAt);

/// <summary>
/// Перенос личности устройства в двух частях (ID-05, Q-03): часть 1 — ключ, часть 2 — подпись
/// владельца над частью 1. Без сервера и без мнемонической фразы; переносится только по
/// явному действию пользователя.
/// </summary>
public static class IdentityTransfer
{
    public const string Scheme = "roy";
    public const string KeyPath = "key";
    public const string SignaturePath = "keysig";

    /// <summary>Домен подписи переноса личности (§5.3).</summary>
    public const string Domain = "roy-identity-export-v1";

    /// <summary>Итераций PBKDF2 для защиты секрета кодовой фразой.</summary>
    public const int KdfIterations = 200_000;

    private const int SaltLength = 16;
    private const int NonceLength = 12;
    private const int SecretLength = 96;

    private const string AlgorithmPlain = "plain";
    private const string AlgorithmEncrypted = "pbkdf2-hmac-sha256/aes-256-gcm";

    /// <summary>
    /// Часть 1: URI с телом ключа. При кодовой фразе секрет шифруется AES-256-GCM,
    /// ключ выводится PBKDF2-HMAC-SHA256.
    /// </summary>
    public static string BuildKeyUri(IdentityKeyPart part, string? passphrase)
    {
        var secret = new byte[SecretLength];
        part.Ed25519SecretKey.CopyTo(secret, 0);
        part.X25519SecretKey.CopyTo(secret, 64);

        var secretNode = new JsonObject();
        if (string.IsNullOrEmpty(passphrase))
        {
            secretNode["alg"] = AlgorithmPlain;
            secretNode["data"] = Convert.ToBase64String(secret);
        }
        else
        {
            var salt = RandomNumberGenerator.GetBytes(SaltLength);
            var nonce = RandomNumberGenerator.GetBytes(NonceLength);
            var key = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(passphrase),
                salt,
                KdfIterations,
                HashAlgorithmName.SHA256,
                32);

            var cipher = new byte[secret.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(nonce, secret, cipher, tag);
            }

            secretNode["alg"] = AlgorithmEncrypted;
            secretNode["iter"] = KdfIterations;
            secretNode["salt"] = Convert.ToBase64String(salt);
            secretNode["nonce"] = Convert.ToBase64String(nonce);
            secretNode["data"] = Convert.ToBase64String(cipher);
            secretNode["tag"] = Convert.ToBase64String(tag);
        }

        var payload = new JsonObject
        {
            ["v"] = part.V,
            ["kind"] = "roy.identity.key",
            ["channel"] = part.ChannelId,
            ["fingerprint"] = part.Fingerprint,
            ["ed25519Public"] = Convert.ToBase64String(part.Ed25519PublicKey),
            ["x25519Public"] = Convert.ToBase64String(part.X25519PublicKey),
            ["createdAt"] = Hashing.FormatTimestamp(part.CreatedAt),
            ["secret"] = secretNode,
        };

        return BuildUri(KeyPath, CanonicalJson.SerializeToString(payload));
    }

    /// <summary>Часть 2: URI с подписью владельца над частью 1.</summary>
    public static string BuildSignatureUri(byte[] signature, string fingerprint)
    {
        var payload = new JsonObject
        {
            ["v"] = ProtocolVersion.Current,
            ["kind"] = "roy.identity.signature",
            ["fingerprint"] = fingerprint,
            ["alg"] = "ed25519",
            ["sig"] = Convert.ToBase64String(signature),
        };

        return BuildUri(SignaturePath, CanonicalJson.SerializeToString(payload));
    }

    /// <summary>Подписываемое представление переноса: домен и тело части 1 как есть в URI.</summary>
    public static byte[] SigningInput(string keyPartToken)
    {
        var domain = Encoding.UTF8.GetBytes(Domain);
        var body = Encoding.UTF8.GetBytes(keyPartToken);
        var buffer = new byte[domain.Length + body.Length];
        domain.CopyTo(buffer, 0);
        body.CopyTo(buffer.AsSpan(domain.Length));
        return buffer;
    }

    /// <summary>Разбор части 1 и расшифровка секрета.</summary>
    public static bool TryParseKeyUri(string input, string? passphrase, out IdentityKeyPart? part, out string? error)
    {
        part = null;
        error = null;

        if (!TryExtractToken(input, KeyPath, out var token, out error))
        {
            return false;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(Hashing.Base64UrlDecode(token!));
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or InvalidOperationException)
        {
            error = "Тело части 1 не декодируется.";
            return false;
        }

        if (node is not JsonObject obj)
        {
            error = "Тело части 1 должно быть объектом.";
            return false;
        }

        if (!string.Equals(JsonRead.String(obj, "kind"), "roy.identity.key", StringComparison.Ordinal))
        {
            error = "Ожидалась часть 1 переноса личности.";
            return false;
        }

        byte[] secret;
        try
        {
            secret = ReadSecret(obj["secret"]?.AsObject(), passphrase);
        }
        catch (CryptographicException)
        {
            error = "Кодовая фраза неверна.";
            return false;
        }
        catch (FormatException)
        {
            error = "Секрет устройства не декодируется.";
            return false;
        }

        if (secret.Length != SecretLength)
        {
            error = "Секрет устройства имеет неверную длину.";
            return false;
        }

        // Метка времени приходит из сети: мусор в поле — отказ (AC-13).
        var createdAt = DateTimeOffset.UnixEpoch;
        var createdAtText = JsonRead.String(obj, "createdAt");
        if (!string.IsNullOrEmpty(createdAtText) && !Hashing.TryParseTimestamp(createdAtText, out createdAt))
        {
            error = "Метка времени не разбирается.";
            part = null;
            return false;
        }

        try
        {
            part = new IdentityKeyPart(
                JsonRead.Int(obj, "v", ProtocolVersion.Current),
                JsonRead.String(obj, "channel"),
                JsonRead.String(obj, "fingerprint"),
                Convert.FromBase64String(JsonRead.String(obj, "ed25519Public")),
                Convert.FromBase64String(JsonRead.String(obj, "x25519Public")),
                secret.AsSpan(0, 64).ToArray(),
                secret.AsSpan(64, 32).ToArray(),
                createdAt);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            error = "Ключи устройства не декодируются.";
            part = null;
            return false;
        }

        return true;
    }

    /// <summary>Разбор части 2: подпись владельца.</summary>
    public static bool TryParseSignatureUri(string input, out byte[]? signature, out string? fingerprint, out string? error)
    {
        signature = null;
        fingerprint = null;
        error = null;

        if (!TryExtractToken(input, SignaturePath, out var token, out error))
        {
            return false;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(Hashing.Base64UrlDecode(token!));
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or InvalidOperationException)
        {
            error = "Тело части 2 не декодируется.";
            return false;
        }

        if (node is not JsonObject obj)
        {
            error = "Тело части 2 должно быть объектом.";
            return false;
        }

        if (!string.Equals(obj["kind"]?.GetValue<string>(), "roy.identity.signature", StringComparison.Ordinal))
        {
            error = "Ожидалась часть 2 переноса личности.";
            return false;
        }

        try
        {
            signature = Convert.FromBase64String(obj["sig"]?.GetValue<string>() ?? string.Empty);
        }
        catch (FormatException)
        {
            error = "Подпись не декодируется.";
            return false;
        }

        fingerprint = obj["fingerprint"]?.GetValue<string>() ?? string.Empty;
        return true;
    }

    /// <summary>Токен части 1 из URI — именно он подписывается.</summary>
    public static bool TryGetKeyToken(string input, out string? token, out string? error)
        => TryExtractToken(input, KeyPath, out token, out error);

    private static bool TryExtractToken(string input, string path, out string? token, out string? error)
    {
        token = null;
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Пустая ссылка переноса.";
            return false;
        }

        var trimmed = input.Trim();
        if (!trimmed.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Ожидалась ссылка вида {Scheme}://{path}/<token>.";
            return false;
        }

        Uri uri;
        try
        {
            uri = new Uri(trimmed);
        }
        catch (UriFormatException)
        {
            // Ссылка не разбирается как адрес — это просто неверная ссылка (AC-13).
            error = $"Ожидалась ссылка вида {Scheme}://{path}/<token>.";
            return false;
        }

        if (!string.Equals(uri.Host, path, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Ожидалась ссылка вида {Scheme}://{path}/<token>.";
            return false;
        }

        token = uri.AbsolutePath.TrimStart('/');
        if (string.IsNullOrEmpty(token))
        {
            error = "Ссылка переноса пуста.";
            return false;
        }

        return true;
    }

    private static string BuildUri(string path, string canonicalPayload)
        => $"{Scheme}://{path}/{Hashing.Base64Url(Encoding.UTF8.GetBytes(canonicalPayload))}";

    private static byte[] ReadSecret(JsonObject? secret, string? passphrase)
    {
        if (secret is null)
        {
            throw new FormatException("Секрет устройства отсутствует.");
        }

        var algorithm = JsonRead.String(secret, "alg", AlgorithmPlain);
        var data = Convert.FromBase64String(JsonRead.String(secret, "data"));

        if (string.Equals(algorithm, AlgorithmPlain, StringComparison.Ordinal))
        {
            return data;
        }

        if (!string.Equals(algorithm, AlgorithmEncrypted, StringComparison.Ordinal))
        {
            throw new FormatException("Неизвестный алгоритм защиты секрета.");
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            throw new FormatException("Требуется кодовая фраза.");
        }

        var salt = Convert.FromBase64String(JsonRead.String(secret, "salt"));
        var nonce = Convert.FromBase64String(JsonRead.String(secret, "nonce"));
        var tag = Convert.FromBase64String(JsonRead.String(secret, "tag"));
        var iterations = JsonRead.Int(secret, "iter", KdfIterations);

        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            32);

        var plain = new byte[data.Length];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Decrypt(nonce, data, tag, plain);
        }

        return plain;
    }
}
