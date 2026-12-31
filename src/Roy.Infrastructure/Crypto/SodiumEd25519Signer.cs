using System.Security.Cryptography;
using Roy.Core.Protocol;
using Sodium;

namespace Roy.Infrastructure.Crypto;

/// <summary>
/// Ed25519 через libsodium (пакет Sodium.Core) — §4.2. Никакой самописной криптографии.
/// </summary>
public sealed class SodiumEd25519Signer : IEd25519Signer
{
    static SodiumEd25519Signer()
    {
        SodiumCore.Init();
    }

    public byte[] Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> publicKey)
    {
        var secret = secretKey.ToArray();
        var publicKeyBytes = publicKey.ToArray();
        if (secret.Length == 0 || publicKeyBytes.Length == 0)
        {
            throw new ArgumentException("Ключи Ed25519 не заданы.");
        }

        var signature = PublicKeyAuth.SignDetached(message.ToArray(), secret);

        // libsodium не проверяет соответствие пары ключей; сверяем явно (§5.3).
        var derived = PublicKeyAuth.ExtractEd25519PublicKeyFromEd25519SecretKey(secret);
        if (!CryptographicOperations.FixedTimeEquals(derived, publicKeyBytes))
        {
            throw new CryptographicException("Пара ключей Ed25519 не согласована.");
        }

        return signature;
    }

    public bool Verify(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message, ReadOnlySpan<byte> publicKey)
        => PublicKeyAuth.VerifyDetached(signature.ToArray(), message.ToArray(), publicKey.ToArray());
}