using System.Security.Cryptography;
using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Хранилище секретов для ПК: DPAPI (Windows) либо AES-GCM с локальным файлом-ключом (§4.2).
/// Файл-ключ — компромисс для Linux/macOS до появления мастер-пароля (§4.2).
/// </summary>
public sealed class DesktopSecretStore : ISecretStore
{
    private readonly byte[] _entropy = "roy-secret-v1"u8.ToArray();
    private readonly string? _keyFile;

    private DesktopSecretStore(string description, string? keyFile = null)
    {
        Description = description;
        _keyFile = keyFile;
    }

    public string Description { get; }

    public static ISecretStore Create(string storageDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            return new DesktopSecretStore("Windows DPAPI (CurrentUser)");
        }

        var keyPath = Path.Combine(storageDirectory, "master.key");
        return new DesktopSecretStore("AES-256-GCM с локальным файлом-ключом", keyPath);
    }

    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Protect(plaintext, _entropy, DataProtectionScope.CurrentUser);
        }

        var key = LoadOrCreateKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plaintext, cipher, tag, _entropy);
        }

        var result = new byte[1 + nonce.Length + tag.Length + cipher.Length];
        result[0] = 1;
        nonce.CopyTo(result, 1);
        tag.CopyTo(result, 1 + nonce.Length);
        cipher.CopyTo(result, 1 + nonce.Length + tag.Length);
        return result;
    }

    public byte[]? Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);

        if (OperatingSystem.IsWindows())
        {
            try
            {
                return ProtectedData.Unprotect(protectedData, _entropy, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        if (protectedData.Length < 1 + 12 + 16 || protectedData[0] != 1)
        {
            return null;
        }

        var nonce = protectedData.AsSpan(1, 12).ToArray();
        var tag = protectedData.AsSpan(13, 16).ToArray();
        var cipher = protectedData.AsSpan(29).ToArray();
        var plaintext = new byte[cipher.Length];

        try
        {
            using var aes = new AesGcm(LoadOrCreateKey(), 16);
            aes.Decrypt(nonce, cipher, tag, plaintext, _entropy);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private byte[] LoadOrCreateKey()
    {
        if (_keyFile is null)
        {
            throw new InvalidOperationException("Путь к файлу-ключу не задан.");
        }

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

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return key;
    }
}