using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;

namespace Roy.Core.Tests;

/// <summary>Инвайты канала (CH-04, §8.1): формат roy://join/&lt;token&gt;, подпись и срок.</summary>
public sealed class ChannelInviteTests
{
    private static readonly SodiumEd25519Signer Signer = new();

    private static (byte[] PublicKey, byte[] SecretKey) FixedKey()
    {
        var seed = new byte[32];
        for (var i = 0; i < seed.Length; i++)
        {
            seed[i] = (byte)(i + 3);
        }

        var pair = Sodium.PublicKeyAuth.GenerateKeyPair(seed);
        return (pair.PublicKey, pair.PrivateKey);
    }

    private static ChannelInvite MakeInvite(
        byte[] publicKey,
        byte[] secretKey,
        DateTimeOffset expiresAt,
        bool singleUse = true)
    {
        var invite = new ChannelInvite(
            ProtocolVersion.Current,
            "chan:test",
            1,
            KeyFingerprint.Create(publicKey),
            "Канал",
            "Описание",
            "seed",
            ["/ip4/127.0.0.1/tcp/4001"],
            expiresAt,
            singleUse);

        return invite.Sign(Signer, secretKey, publicKey);
    }

    [Fact]
    public void Инвайт_разбирается_и_сохраняет_данные()
    {
        var (publicKey, secretKey) = FixedKey();
        var invite = MakeInvite(publicKey, secretKey, DateTimeOffset.UtcNow.AddHours(24));

        Assert.True(ChannelInvite.TryParse(invite.ToUri(), out var parsed, out var error));
        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal("chan:test", parsed!.Channel);
        Assert.Equal("Канал", parsed.Name);
        Assert.Equal(KeyFingerprint.Create(publicKey), parsed.OwnerEd25519);
        Assert.Single(parsed.EntryPoints);
    }

    [Fact]
    public void Подпись_инвайта_проверяется()
    {
        var (publicKey, secretKey) = FixedKey();
        var invite = MakeInvite(publicKey, secretKey, DateTimeOffset.UtcNow.AddHours(24));

        Assert.True(invite.VerifySignature(Signer, invite.OwnerEd25519));
    }

    [Fact]
    public void Подделанный_инвайт_не_проходит_проверку()
    {
        var (publicKey, secretKey) = FixedKey();
        var invite = MakeInvite(publicKey, secretKey, DateTimeOffset.UtcNow.AddHours(24));

        // Подмена тела инвайта ломает подпись.
        var tampered = invite with { Name = "Чужой канал" };
        var parts = invite.Token.Split('.');

        Assert.False(tampered.VerifySignature(Signer, invite.OwnerEd25519));
        Assert.Equal(2, parts.Length);
    }

    [Fact]
    public void Просроченный_инвайт_отклоняется()
    {
        var (publicKey, secretKey) = FixedKey();
        var invite = MakeInvite(publicKey, secretKey, DateTimeOffset.UtcNow.AddHours(-1));

        Assert.True(invite.IsExpired(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Некорректная_ссылка_отклоняется()
    {
        Assert.False(ChannelInvite.TryParse("не ссылка", out _, out var error));
        Assert.NotNull(error);

        Assert.False(ChannelInvite.TryParse("roy://other/abc", out _, out _));
        Assert.False(ChannelInvite.TryParse("roy://join/abc", out _, out _));
    }

    [Fact]
    public void Токен_длиннее_четырёх_килобайт_отклоняется()
    {
        var longToken = new string('a', ChannelInvite.MaxTokenBytes + 1);

        Assert.False(ChannelInvite.TryParse("roy://join/" + longToken, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Авторское_приглашение_живёт_сутки()
    {
        Assert.Equal(TimeSpan.FromHours(24), ChannelInvite.AuthorInviteLifetime);
    }
}
