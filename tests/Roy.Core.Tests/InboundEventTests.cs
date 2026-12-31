using System.Text.Json.Nodes;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;

namespace Roy.Core.Tests;

/// <summary>
/// Негативные тесты приёма чужих событий (§5.3, §5.4, AU-04, AU-05, §5.11).
/// Проверяется, что событие с чужой подписью, чужим автором или чужой эпохой не попадает в ленту.
/// </summary>
public sealed class InboundEventTests
{
    private static readonly SodiumEd25519Signer Signer = new();

    private static (byte[] PublicKey, byte[] SecretKey) FixedKey(byte seed)
    {
        var material = new byte[32];
        for (var i = 0; i < material.Length; i++)
        {
            material[i] = (byte)(seed + i);
        }

        var pair = Sodium.PublicKeyAuth.GenerateKeyPair(material);
        return (pair.PublicKey, pair.PrivateKey);
    }

    private static ChannelManifest ManifestFor(byte[] publicKey, int epoch = 1)
    {
        var fingerprint = KeyFingerprint.Create(publicKey);
        return new ChannelManifest(
            "chan:test",
            ProtocolVersion.Current,
            epoch,
            new ManifestOwner(fingerprint, string.Empty),
            "Канал",
            string.Empty,
            "seed",
            [new ManifestAuthor(fingerprint, string.Empty, ManifestRoles.Owner)],
            ChannelManifest.DefaultPostingPolicy,
            DateTimeOffset.UtcNow);
    }

    private static SignedEvent SignedPost(byte[] publicKey, byte[] secretKey, int epoch = 1, string text = "Текст")
    {
        var evt = new ChannelEvent
        {
            Type = EventTypes.PostCreate,
            Channel = "chan:test",
            Author = KeyFingerprint.Create(publicKey),
            Epoch = epoch,
            Lamport = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            Body = new JsonObject { ["text"] = text, ["allowComments"] = true },
        };

        return EventSigning.Sign(evt, Signer, secretKey, publicKey);
    }

    [Fact]
    public void Событие_с_верной_подписью_принимается()
    {
        var (publicKey, secretKey) = FixedKey(1);
        var manifest = ManifestFor(publicKey);
        var evt = SignedPost(publicKey, secretKey);

        var decision = InboundEventPolicy.Evaluate(evt, manifest, Signer, true, false, false);

        Assert.Equal(InboundDecision.Accepted, decision);
    }

    [Fact]
    public void Событие_подписанное_чужим_ключом_отклоняется()
    {
        var (ownerPublic, ownerSecret) = FixedKey(1);
        var (otherPublic, otherSecret) = FixedKey(50);
        var manifest = ManifestFor(ownerPublic);

        // Событие собрано верным автором, но подписано чужим ключом:
        // подпись берётся из подписи события другого автора.
        var signed = SignedPost(ownerPublic, ownerSecret);
        var foreign = SignedPost(otherPublic, otherSecret);

        var forged = signed with { Signature = foreign.Signature };

        var decision = InboundEventPolicy.Evaluate(forged, manifest, Signer, true, false, false);

        Assert.Equal(InboundDecision.RejectedBadSignature, decision);
    }

    [Fact]
    public void Событие_от_неизвестного_автора_отклоняется()
    {
        var (ownerPublic, _) = FixedKey(1);
        var (otherPublic, otherSecret) = FixedKey(50);
        var manifest = ManifestFor(ownerPublic);
        var evt = SignedPost(otherPublic, otherSecret);

        var decision = InboundEventPolicy.Evaluate(evt, manifest, Signer, true, false, false);

        Assert.Equal(InboundDecision.RejectedUnknownAuthor, decision);
    }

    [Fact]
    public void Событие_с_чужой_эпохой_отклоняется()
    {
        var (publicKey, secretKey) = FixedKey(1);
        var manifest = ManifestFor(publicKey, epoch: 2);
        var evt = SignedPost(publicKey, secretKey, epoch: 1);

        var decision = InboundEventPolicy.Evaluate(evt, manifest, Signer, true, false, false);

        Assert.Equal(InboundDecision.RejectedEpochMismatch, decision);
    }

    [Fact]
    public void Событие_без_манифеста_отклоняется()
    {
        var (publicKey, secretKey) = FixedKey(1);
        var evt = SignedPost(publicKey, secretKey);

        var decision = InboundEventPolicy.Evaluate(evt, null, Signer, true, false, false);

        Assert.Equal(InboundDecision.RejectedUnknownAuthor, decision);
    }

    [Fact]
    public void Эквивокация_фиксируется_как_конфликт()
    {
        var (publicKey, secretKey) = FixedKey(1);
        var manifest = ManifestFor(publicKey);
        var evt = SignedPost(publicKey, secretKey);

        var decision = InboundEventPolicy.Evaluate(evt, manifest, Signer, true, hasEquivocation: true, false);

        Assert.Equal(InboundDecision.Conflict, decision);
    }

    [Fact]
    public void Неизвестный_тип_сохраняется_но_не_отображается()
    {
        var (publicKey, secretKey) = FixedKey(1);
        var manifest = ManifestFor(publicKey);

        var evt = new ChannelEvent
        {
            Type = "future.event",
            Channel = "chan:test",
            Author = KeyFingerprint.Create(publicKey),
            Epoch = 1,
            Lamport = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            Body = new JsonObject { ["x"] = 1 },
        };

        var signed = EventSigning.Sign(evt, Signer, secretKey, publicKey);
        var decision = InboundEventPolicy.Evaluate(signed, manifest, Signer, true, false, false);

        Assert.Equal(InboundDecision.AcceptedNotDisplayed, decision);
    }

    [Fact]
    public void Версия_выше_поддерживаемой_отклоняется()
    {
        var (publicKey, secretKey) = FixedKey(1);
        var manifest = ManifestFor(publicKey);

        var evt = new ChannelEvent
        {
            V = ProtocolVersion.Current + 1,
            Type = EventTypes.PostCreate,
            Channel = "chan:test",
            Author = KeyFingerprint.Create(publicKey),
            Epoch = 1,
            Lamport = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            Body = new JsonObject { ["text"] = "Текст" },
        };

        var signed = EventSigning.Sign(evt, Signer, secretKey, publicKey);
        var decision = InboundEventPolicy.Evaluate(signed, manifest, Signer, true, false, false);

        Assert.Equal(InboundDecision.RejectedVersionTooNew, decision);
    }

    [Fact]
    public void Исключённый_автор_определяется_по_новой_эпохе()
    {
        var (ownerPublic, _) = FixedKey(1);
        var (authorPublic, _) = FixedKey(20);

        var previous = new ChannelManifest(
            "chan:test",
            ProtocolVersion.Current,
            1,
            new ManifestOwner(KeyFingerprint.Create(ownerPublic), string.Empty),
            "Канал",
            string.Empty,
            "seed",
            [
                new ManifestAuthor(KeyFingerprint.Create(ownerPublic), string.Empty, ManifestRoles.Owner),
                new ManifestAuthor(KeyFingerprint.Create(authorPublic), string.Empty, ManifestRoles.Author),
            ],
            ChannelManifest.DefaultPostingPolicy,
            DateTimeOffset.UtcNow);

        var current = previous with
        {
            Epoch = 2,
            Authors = [new ManifestAuthor(KeyFingerprint.Create(ownerPublic), string.Empty, ManifestRoles.Owner)],
        };

        Assert.True(AuthorExclusion.IsExcluded(current, previous, KeyFingerprint.Create(authorPublic)));
        Assert.False(AuthorExclusion.IsExcluded(current, previous, KeyFingerprint.Create(ownerPublic)));
    }
}
