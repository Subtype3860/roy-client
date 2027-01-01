using System.Security.Cryptography;
using System.Text;

namespace Roy.Core.Protocol;

/// <summary>Хеширование и текстовые представления идентификаторов.</summary>
public static class Hashing
{
    public static byte[] Sha256(ReadOnlySpan<byte> data) => SHA256.HashData(data);

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(Sha256(data)).ToLowerInvariant();

    /// <summary>Base32 в нижнем регистре без заполнения (RFC 4648) — для читаемых отпечатков ключей.</summary>
    public static string Base32(ReadOnlySpan<byte> data)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        if (data.Length == 0)
        {
            return string.Empty;
        }

        var result = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                result.Append(alphabet[(buffer >> bits) & 0x1F]);
            }
        }

        if (bits > 0)
        {
            result.Append(alphabet[(buffer << (5 - bits)) & 0x1F]);
        }

        return result.ToString();
    }

    /// <summary>Обратное преобразование Base32 (RFC 4648, нижний регистр, без заполнения).</summary>
    public static byte[] Base32Decode(string value)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        var output = new List<byte>((value.Length * 5) / 8);
        var buffer = 0;
        var bits = 0;
        foreach (var ch in value)
        {
            var index = alphabet.IndexOf(ch);
            if (index < 0)
            {
                throw new FormatException("Недопустимый символ Base32: " + ch);
            }

            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)((buffer >> bits) & 0xFF));
            }
        }

        return output.ToArray();
    }

    /// <summary>Base64 в URL-безопасном варианте без заполнения — для инвайтов и ссылок.</summary>
    public static string Base64Url(ReadOnlySpan<byte> data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Обратное преобразование Base64 URL-безопасного варианта.</summary>
    public static byte[] Base64UrlDecode(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        var padding = normalized.Length % 4;
        if (padding is 2)
        {
            normalized += "==";
        }
        else if (padding is 3)
        {
            normalized += "=";
        }
        else if (padding is 1)
        {
            throw new FormatException("Некорректная длина Base64.");
        }

        return Convert.FromBase64String(normalized);
    }

    /// <summary>Формат времени в протоколе: UTC, миллисекунды, литерал Z.</summary>
    public static string FormatTimestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTimestamp(string value)
        => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

    /// <summary>
    /// Метка времени из недоверенного источника: неразбираемое значение — отказ,
    /// а не исключение (§6.14). Разбор отдаёт наружу только корректные метки.
    /// </summary>
    public static bool TryParseTimestamp(string? value, out DateTimeOffset parsed)
    {
        parsed = DateTimeOffset.UnixEpoch;

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out parsed))
        {
            parsed = DateTimeOffset.UnixEpoch;
            return false;
        }

        return true;
    }
}
