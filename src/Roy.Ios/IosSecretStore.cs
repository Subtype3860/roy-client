using System.Security.Cryptography;
using Foundation;
using Security;
using Roy.Platform.Abstractions;

namespace Roy.Ios;

/// <summary>
/// Хранилище секретов iOS (§4.2): ключ живёт в Keychain, шифр AES-256-GCM.
/// Ключ создаётся при первом обращении и остаётся в системе до удаления
/// приложения или сброса Keychain.
/// </summary>
public sealed class IosSecretStore : ISecretStore
{
    private const string Service = "net.roy.client";
    private const string KeyAccount = "secret-key-v1";
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private readonly byte[] _entropy = "roy-secret-v1"u8.ToArray();

    public string Description => "iOS Keychain (AES-256-GCM)";

    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        var key = LoadOrCreateKey();
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var cipherText = new byte[plaintext.Length];
        var tag = new byte[TagLength];

        using (var aes = new AesGcm(key, TagLength))
        {
            aes.Encrypt(nonce, plaintext, cipherText, tag, _entropy);
        }

        var result = new byte[1 + NonceLength + TagLength + cipherText.Length];
        result[0] = 1;
        nonce.CopyTo(result, 1);
        tag.CopyTo(result, 1 + NonceLength);
        cipherText.CopyTo(result, 1 + NonceLength + TagLength);
        return result;
    }

    public byte[]? Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);

        if (protectedData.Length < 1 + NonceLength + TagLength || protectedData[0] != 1)
        {
            return null;
        }

        try
        {
            var nonce = protectedData.AsSpan(1, NonceLength).ToArray();
            var tag = protectedData.AsSpan(1 + NonceLength, TagLength).ToArray();
            var cipherText = protectedData.AsSpan(1 + NonceLength + TagLength).ToArray();
            var plaintext = new byte[cipherText.Length];

            using var aes = new AesGcm(LoadOrCreateKey(), TagLength);
            aes.Decrypt(nonce, cipherText, tag, plaintext, _entropy);
            return plaintext;
        }
        catch (Exception)
        {
            // Повреждённый или чужой секрет: личность не восстанавливается.
            return null;
        }
    }

    /// <summary>Ключ из Keychain: при первом обращении он там появляется.</summary>
    private byte[] LoadOrCreateKey()
    {
        var query = new SecRecord(SecRecordType.GenericPassword)
        {
            Class = SecKeychainItemClass.GenericPassword,
            Service = Service,
            Account = KeyAccount,
        };

        SecStatus status;
        var existing = SecItemCopyMatching(query, out status);
        if (status == SecStatus.Success && existing is not null)
        {
            return existing.ToArray();
        }

        var key = RandomNumberGenerator.GetBytes(32);
        var record = new SecRecord(SecRecordType.GenericPassword)
        {
            Class = SecKeychainItemClass.GenericPassword,
            Service = Service,
            Account = KeyAccount,
            ValueData = NSData.FromArray(key),
        };

        SecItemAdd(record, out status);
        return key;
    }
}
