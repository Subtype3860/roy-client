using System.Security.Cryptography;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>Тестовое хранилище секретов: AES-256-GCM с ключом в памяти процесса.</summary>
internal sealed class TestSecretStore : ISecretStore
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public string Description => "Тестовое хранилище секретов (AES-256-GCM, ключ в памяти).";

    public byte[] Protect(byte[] plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];

        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, plaintext, cipher, tag);

        var result = new byte[1 + nonce.Length + tag.Length + cipher.Length];
        result[0] = 1;
        nonce.CopyTo(result, 1);
        tag.CopyTo(result, 1 + nonce.Length);
        cipher.CopyTo(result, 1 + nonce.Length + tag.Length);
        return result;
    }

    public byte[]? Unprotect(byte[] protectedData)
    {
        if (protectedData.Length < 29 || protectedData[0] != 1)
        {
            return null;
        }

        var nonce = protectedData.AsSpan(1, 12).ToArray();
        var tag = protectedData.AsSpan(13, 16).ToArray();
        var cipher = protectedData.AsSpan(29).ToArray();
        var plaintext = new byte[cipher.Length];

        try
        {
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(nonce, cipher, tag, plaintext);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
