using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;

namespace Roy.Core.Tests;

public sealed class EventSigningTests
{
    private static readonly SodiumEd25519Signer Signer = new();

    /// <summary>Фиксированное зерно: тест-вектор воспроизводим на любой машине (§5.3).</summary>
    private static (byte[] PublicKey, byte[] SecretKey) FixedKey()
    {
        var seed = new byte[32];
        for (var i = 0; i < seed.Length; i++)
        {
            seed[i] = (byte)(i + 1);
        }

        var pair = Sodium.PublicKeyAuth.GenerateKeyPair(seed);
        return (pair.PublicKey, pair.PrivateKey);
    }

    private static ChannelEvent PostEvent(string text = "Тестовая публикация") => new()
    {
        Type = EventTypes.PostCreate,
        Channel = "chan:test",
        Author = "ed25519:test",
        Epoch = 1,
        Lamport = 7,
        Parents = ["sha256:parent"],
        CreatedAt = new DateTimeOffset(2026, 12, 29, 9, 41, 0, TimeSpan.Zero),
        Body = new JsonObject
        {
            ["text"] = text,
            ["allowComments"] = true,
        },
    };

    [Fact]
    public void Подпись_проверяется_на_исходных_байтах()
    {
        var (publicKey, secretKey) = FixedKey();
        var evt = PostEvent();

        var signed = EventSigning.Sign(evt, Signer, secretKey, publicKey);

        Assert.True(EventSigning.Verify(signed, Signer, publicKey));
    }

    [Fact]
    public void Идентификатор_считается_как_SHA256_от_домена_байтов_и_подписи()
    {
        var (publicKey, secretKey) = FixedKey();
        var evt = PostEvent();

        var signed = EventSigning.Sign(evt, Signer, secretKey, publicKey);

        // Независимый пересчёт по формуле §5.3.
        var expected = "sha256:" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(SignatureDomain.EventIdDomain)
            .Concat(signed.SignedBytes)
            .Concat(signed.Signature)
            .ToArray())).ToLowerInvariant();

        Assert.Equal(expected, signed.Id);
        Assert.StartsWith("sha256:", signed.Id, StringComparison.Ordinal);
    }

    [Fact]
    public void Подписанное_представление_не_содержит_id_и_sig()
    {
        var (publicKey, secretKey) = FixedKey();
        var evt = PostEvent();

        var signed = EventSigning.Sign(evt, Signer, secretKey, publicKey);

        Assert.False(signed.Payload.ContainsKey("id"));
        Assert.False(signed.Payload.ContainsKey("sig"));
    }

    [Fact]
    public void Подмена_полезной_нагрузки_ломает_проверку()
    {
        var (publicKey, secretKey) = FixedKey();
        var evt = PostEvent();

        var signed = EventSigning.Sign(evt, Signer, secretKey, publicKey);
        signed.Payload["text"] = "Подменённый текст";

        Assert.False(EventSigning.Verify(signed, Signer, publicKey));
    }

    [Fact]
    public void Подпись_детерминирована()
    {
        var (publicKey, secretKey) = FixedKey();

        var first = EventSigning.Sign(PostEvent(), Signer, secretKey, publicKey);
        var second = EventSigning.Sign(PostEvent(), Signer, secretKey, publicKey);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Signature, second.Signature);
    }

    [Fact]
    public void Порядок_полей_в_исходном_объекте_не_влияет_на_подпись()
    {
        var (publicKey, secretKey) = FixedKey();

        var first = new ChannelEvent
        {
            Type = EventTypes.PostCreate,
            Channel = "chan:test",
            Author = "ed25519:test",
            Epoch = 1,
            Lamport = 7,
            CreatedAt = new DateTimeOffset(2026, 12, 29, 9, 41, 0, TimeSpan.Zero),
            Body = new JsonObject { ["text"] = "Один", ["allowComments"] = true },
        };

        var second = new ChannelEvent
        {
            Type = EventTypes.PostCreate,
            Channel = "chan:test",
            Author = "ed25519:test",
            Epoch = 1,
            Lamport = 7,
            CreatedAt = new DateTimeOffset(2026, 12, 29, 9, 41, 0, TimeSpan.Zero),
            Body = new JsonObject { ["allowComments"] = true, ["text"] = "Один" },
        };

        Assert.Equal(
            EventSigning.Sign(first, Signer, secretKey, publicKey).Id,
            EventSigning.Sign(second, Signer, secretKey, publicKey).Id);
    }
}