using Sodium;
using Roy.Application.Abstractions;

namespace Roy.Infrastructure.Crypto;

/// <summary>
/// Шифрование личных сообщений через libsodium (DM-02): эфемерный X25519 отправителя
/// и статический X25519 получателя, AEAD XChaCha20-Poly1305. Собственной криптографии нет.
/// </summary>
public sealed class SodiumDirectMessageCrypto : IDirectMessageCrypto
{
    static SodiumDirectMessageCrypto()
    {
        SodiumCore.Init();
    }

    public DirectMessageSealed Seal(
        ReadOnlySpan<byte> plaintext,
        byte[] recipientX25519PublicKey,
        ReadOnlySpan<byte> associatedData)
    {
        var ephemeralSecret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(ScalarMult.ScalarBytes);
        var ephemeralPublic = ScalarMult.Base(ephemeralSecret);
        var shared = ScalarMult.Mult(ephemeralSecret, recipientX25519PublicKey);
        var nonce = SecretAeadXChaCha20Poly1305.GenerateNonce();

        var ciphertext = SecretAeadXChaCha20Poly1305.Encrypt(
            plaintext.ToArray(),
            nonce,
            shared,
            associatedData.ToArray());

        Array.Clear(shared);
        Array.Clear(ephemeralSecret);

        return new DirectMessageSealed(ephemeralPublic, nonce, ciphertext);
    }

    public byte[] Open(
        ReadOnlySpan<byte> ciphertext,
        byte[] ephemeralPublicKey,
        byte[] nonce,
        byte[] recipientX25519SecretKey,
        ReadOnlySpan<byte> associatedData)
    {
        var shared = ScalarMult.Mult(recipientX25519SecretKey, ephemeralPublicKey);

        try
        {
            return SecretAeadXChaCha20Poly1305.Decrypt(
                ciphertext.ToArray(),
                nonce,
                shared,
                associatedData.ToArray());
        }
        finally
        {
            Array.Clear(shared);
        }
    }
}
