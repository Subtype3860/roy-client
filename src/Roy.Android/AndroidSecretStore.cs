using System.Security.Cryptography;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Roy.Platform.Abstractions;

namespace Roy.Android;

/// <summary>
/// Хранилище секретов Android (§4.2): ключ живёт в Android Keystore, шифр AES-256-GCM.
/// Если Keystore недоступен, секрет хранится локальным файлом-ключом — тот же
/// компромисс, что на ПК без DPAPI. Выбор способа виден в описании хранилища.
/// </summary>
public sealed class AndroidSecretStore : ISecretStore
{
    private const string KeyAlias = "roy-secret-v1";
    private const string Provider = "AndroidKeyStore";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private readonly byte[] _entropy = "roy-secret-v1"u8.ToArray();
    private readonly bool _useKeystore;
    private readonly string _keyFile;

    private AndroidSecretStore(string description, bool useKeystore, string keyFile)
    {
        Description = description;
        _useKeystore = useKeystore;
        _keyFile = keyFile;
    }

    public string Description { get; }

    /// <summary>
    /// Создаёт хранилище: сначала пробуется Keystore, при отказе — файл-ключ.
    /// </summary>
    public static ISecretStore Create(string storageDirectory)
    {
        var keyFile = Path.Combine(storageDirectory, "master.key");

        try
        {
            using var probe = KeyStore.GetInstance(Provider);
            probe.Load((KeyStore.LoadStoreParameter?)null);

            return new AndroidSecretStore("Android Keystore (AES-256-GCM)", useKeystore: true, keyFile: keyFile);
        }
        catch (Exception)
        {
            // Keystore недоступен: секрет хранится файлом-ключом, описание честное.
            return new AndroidSecretStore("AES-256-GCM с локальным файлом-ключом", useKeystore: false, keyFile: keyFile);
        }
    }

    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        if (_useKeystore)
        {
            return ProtectWithKeystore(plaintext);
        }

        return ProtectWithFileKey(plaintext);
    }

    public byte[]? Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);

        if (protectedData.Length < 2)
        {
            return null;
        }

        try
        {
            return protectedData[0] switch
            {
                1 => UnprotectWithKeystore(protectedData),
                2 => UnprotectWithFileKey(protectedData),
                _ => null,
            };
        }
        catch (Exception)
        {
            // Повреждённый или чужой секрет: личность не восстанавливается.
            return null;
        }
    }

    /// <summary>Шифрование ключом Keystore: [1][iv][шифротекст с тегом].</summary>
    private byte[] ProtectWithKeystore(byte[] plaintext)
    {
        var cipher = Cipher.GetInstance(Transformation);
        cipher.Init(CipherMode.Encrypt, GetOrCreateKey());

        var iv = cipher.Iv;
        var encrypted = cipher.DoFinal(plaintext);

        var result = new byte[1 + iv.Length + encrypted.Length];
        result[0] = 1;
        iv.CopyTo(result, 1);
        encrypted.CopyTo(result, 1 + iv.Length);
        return result;
    }

    /// <summary>Расшифровка ключом Keystore.</summary>
    private byte[]? UnprotectWithKeystore(byte[] data)
    {
        var iv = data.AsSpan(1, 12).ToArray();
        var encrypted = data.AsSpan(13).ToArray();

        var cipher = Cipher.GetInstance(Transformation);
        cipher.Init(CipherMode.Decrypt, GetOrCreateKey(), new GCMParameterSpec(128, iv));
        return cipher.DoFinal(encrypted);
    }

    /// <summary>Шифрование файлом-ключом: [2][nonce][тег][шифротекст].</summary>
    private byte[] ProtectWithFileKey(byte[] plaintext)
    {
        var key = LoadOrCreateKey();
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var cipherText = new byte[plaintext.Length];
        var tag = new byte[TagLength];

        using (var aes = new AesGcm(key, TagLength))
        {
            aes.Encrypt(nonce, plaintext, cipherText, tag, _entropy);
        }

        var result = new byte[1 + NonceLength + TagLength + cipherText.Length];
        result[0] = 2;
        nonce.CopyTo(result, 1);
        tag.CopyTo(result, 1 + NonceLength);
        cipherText.CopyTo(result, 1 + NonceLength + TagLength);
        return result;
    }

    /// <summary>Расшифровка файлом-ключом.</summary>
    private byte[]? UnprotectWithFileKey(byte[] data)
    {
        if (data.Length < 1 + NonceLength + TagLength)
        {
            return null;
        }

        var nonce = data.AsSpan(1, NonceLength).ToArray();
        var tag = data.AsSpan(1 + NonceLength, TagLength).ToArray();
        var cipherText = data.AsSpan(1 + NonceLength + TagLength).ToArray();
        var plaintext = new byte[cipherText.Length];

        using var aes = new AesGcm(LoadOrCreateKey(), TagLength);
        aes.Decrypt(nonce, cipherText, tag, plaintext, _entropy);
        return plaintext;
    }

    /// <summary>Ключ Keystore: создаётся при первом обращении и живёт в системе.</summary>
    private SecretKey GetOrCreateKey()
    {
        using var keyStore = KeyStore.GetInstance(Provider);
        keyStore.Load((KeyStore.LoadStoreParameter?)null);

        if (keyStore.ContainsAlias(KeyAlias))
        {
            var existing = keyStore.GetKey(KeyAlias, null);
            if (existing is SecretKey secret)
            {
                return secret;
            }
        }

        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider);
        var spec = new KeyGenParameterSpec.Builder(
                KeyAlias,
                KeyProperties.PurposeEncrypt | KeyProperties.PurposeDecrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetRandomizedEncryptionRequired(true)
            .Build();

        generator.Init(spec);
        return generator.GenerateKey();
    }

    /// <summary>Файл-ключ: создаётся при первом обращении и лежит в приватном каталоге.</summary>
    private byte[] LoadOrCreateKey()
    {
        var directory = Path.GetDirectoryName(_keyFile);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(_keyFile))
        {
            return File.ReadAllBytes(_keyFile);
        }

        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(_keyFile, key);
        return key;
    }
}
