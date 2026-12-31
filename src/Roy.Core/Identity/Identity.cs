using System.Text;
using System.Text.Json.Nodes;
using Roy.Core.Protocol;

namespace Roy.Core.Identity;

public sealed record IdentityKeyPair(
    byte[] Ed25519PublicKey,
    byte[] Ed25519SecretKey,
    byte[] X25519PublicKey,
    byte[] X25519SecretKey);

/// <summary>Личность устройства: ключи, отпечаток и собственный канал (§5.3, ID-01).</summary>
public sealed record Identity(
    IdentityKeyPair Keys,
    string Fingerprint,
    string ShortFingerprint,
    string ChannelId);

public static class KeyFingerprint
{
    public const string Prefix = "ed25519:";

    public static string Create(ReadOnlySpan<byte> ed25519PublicKey) => Prefix + Hashing.Base32(ed25519PublicKey);

    /// <summary>Короткая форма для показа в интерфейсе (§5.3).</summary>
    public static string Short(string fingerprint)
    {
        var body = fingerprint.StartsWith(Prefix, StringComparison.Ordinal) ? fingerprint[Prefix.Length..] : fingerprint;
        return body.Length <= 12 ? body : body[..12];
    }
}

public static class ChannelId
{
    public const string Prefix = "chan:";

    /// <summary>channelId = H("roy-channel-v1" || ownerEd25519 || nonce) (§5.4).</summary>
    public static string Compute(ReadOnlySpan<byte> ownerEd25519PublicKey, ReadOnlySpan<byte> nonce)
    {
        var domain = Encoding.UTF8.GetBytes(SignatureDomain.ChannelIdDomain);
        var buffer = new byte[domain.Length + ownerEd25519PublicKey.Length + nonce.Length];
        domain.CopyTo(buffer, 0);
        ownerEd25519PublicKey.CopyTo(buffer.AsSpan(domain.Length));
        nonce.CopyTo(buffer.AsSpan(domain.Length + ownerEd25519PublicKey.Length));
        return Prefix + Hashing.Base32(Hashing.Sha256(buffer));
    }
}

/// <summary>Детерминированный идентикон identicon-v1 (§1.3, §9.3).</summary>
public sealed class Identicon
{
    public const int GridSize = 5;
    private const string Domain = "identicon-v1";

    private Identicon(bool[,] cells, string foregroundHex, string backgroundHex)
    {
        Cells = cells;
        ForegroundHex = foregroundHex;
        BackgroundHex = backgroundHex;
    }

    public bool[,] Cells { get; }

    public string ForegroundHex { get; }

    public string BackgroundHex { get; }

    public static Identicon FromPublicKey(ReadOnlySpan<byte> publicKey)
    {
        var domain = Encoding.UTF8.GetBytes(Domain);
        var buffer = new byte[domain.Length + publicKey.Length];
        domain.CopyTo(buffer, 0);
        publicKey.CopyTo(buffer.AsSpan(domain.Length));
        var digest = System.Security.Cryptography.SHA256.HashData(buffer);

        var foregroundHue = digest[0] * 360 / 256.0;
        var backgroundHue = digest[1] * 360 / 256.0;

        var cells = new bool[GridSize, GridSize];
        var bit = 0;
        for (var row = 0; row < (GridSize + 1) / 2; row++)
        {
            for (var column = 0; column <= GridSize / 2; column++)
            {
                var on = ((digest[2 + (bit >> 3)] >> (bit & 7)) & 1) == 1;
                bit++;
                cells[row, column] = on;
                cells[row, GridSize - 1 - column] = on;
            }
        }

        cells[2, 2] = true;

        return new Identicon(
            cells,
            HslToHex(foregroundHue, 0.62, 0.42),
            HslToHex(backgroundHue, 0.18, 0.88));
    }

    private static string HslToHex(double hue, double saturation, double lightness)
    {
        var c = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var x = c * (1 - Math.Abs(hue / 60 % 2 - 1));
        var m = lightness - c / 2;
        double r, g, b;
        if (hue < 60) { r = c; g = x; b = 0; }
        else if (hue < 120) { r = x; g = c; b = 0; }
        else if (hue < 180) { r = 0; g = c; b = x; }
        else if (hue < 240) { r = 0; g = x; b = c; }
        else if (hue < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }

        return $"#{ToHex(r + m)}{ToHex(g + m)}{ToHex(b + m)}";
    }

    private static string ToHex(double value)
    {
        var scaled = (int)Math.Round(Math.Clamp(value, 0, 1) * 255);
        return scaled.ToString("x2", System.Globalization.CultureInfo.InvariantCulture);
    }
}