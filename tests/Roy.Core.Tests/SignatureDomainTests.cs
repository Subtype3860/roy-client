using System.Text.Json.Nodes;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;

namespace Roy.Core.Tests;

/// <summary>
/// Домен подписи (§5.3): подпись вычисляется над domain || signed_bytes, где домен разделяет типы.
/// Это гарантирует, что событие одного типа нельзя выдать за событие другого.
/// </summary>
public sealed class SignatureDomainTests
{
    private static readonly SodiumEd25519Signer Signer = new();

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

    private static ChannelEvent Event(string type)
        => new()
        {
            Type = type,
            Channel = "chan:test",
            Author = "ed25519:test",
            Epoch = 1,
            Lamport = 1,
            CreatedAt = new DateTimeOffset(2026, 12, 29, 9, 41, 0, TimeSpan.Zero),
            Body = new JsonObject { ["text"] = "Текст" },
        };

    [Fact]
    public void Домен_разделяет_типы_событий()
    {
        Assert.Equal("roy-event-v1/post.create", SignatureDomain.ForEvent(EventTypes.PostCreate));
        Assert.Equal("roy-event-v1/post.comment", SignatureDomain.ForEvent(EventTypes.PostComment));
        Assert.NotEqual(
            SignatureDomain.ForEvent(EventTypes.PostCreate),
            SignatureDomain.ForEvent(EventTypes.PostComment));
    }

    [Fact]
    public void Подпись_без_домена_не_проходит_проверку()
    {
        var (publicKey, secretKey) = FixedKey();
        var signed = EventSigning.Sign(Event(EventTypes.PostCreate), Signer, secretKey, publicKey);

        // Подпись вычислена над domain || signed_bytes, поэтому подпись «просто над payload» не подходит.
        Assert.False(Signer.Verify(signed.Signature, signed.SignedBytes, publicKey));
        Assert.True(EventSigning.Verify(signed, Signer, publicKey));
    }

    [Fact]
    public void Подпись_другого_типа_не_подходит()
    {
        var (publicKey, secretKey) = FixedKey();
        var signed = EventSigning.Sign(Event(EventTypes.PostCreate), Signer, secretKey, publicKey);

        // Тот же байтовый поток, но с доменом другого типа.
        var otherDomain = Signer.Verify(
            signed.Signature,
            EventSigning.SigningInput(EventTypes.PostComment, signed.SignedBytes),
            publicKey);

        Assert.False(otherDomain);
    }

    [Fact]
    public void Подписываемый_поток_начинается_с_домена()
    {
        var (publicKey, secretKey) = FixedKey();
        var signed = EventSigning.Sign(Event(EventTypes.PostCreate), Signer, secretKey, publicKey);

        var domain = System.Text.Encoding.UTF8.GetBytes(SignatureDomain.ForEvent(EventTypes.PostCreate));

        Assert.Equal(domain.Length + signed.SignedBytes.Length, signed.SigningInput.Length);
        Assert.True(signed.SigningInput.Take(domain.Length).SequenceEqual(domain));
        Assert.True(signed.SigningInput.Skip(domain.Length).SequenceEqual(signed.SignedBytes));
    }
}
