using System.Text;
using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Core.Tests;

public sealed class IdentityTests
{
    [Fact]
    public void Идентификатор_канала_детерминирован()
    {
        var owner = Encoding.UTF8.GetBytes("owner-public-key");
        var nonce = new byte[32];

        Assert.Equal(ChannelId.Compute(owner, nonce), ChannelId.Compute(owner, nonce));
    }

    [Fact]
    public void Разные_владельцы_дают_разные_каналы()
    {
        var nonce = new byte[32];

        Assert.NotEqual(
            ChannelId.Compute(Encoding.UTF8.GetBytes("owner-a"), nonce),
            ChannelId.Compute(Encoding.UTF8.GetBytes("owner-b"), nonce));
    }

    [Fact]
    public void Идентификатор_канала_начинается_с_префикса_chan()
    {
        var id = ChannelId.Compute(Encoding.UTF8.GetBytes("owner"), new byte[32]);

        Assert.StartsWith("chan:", id, StringComparison.Ordinal);
    }

    [Fact]
    public void Отпечаток_ключа_восстанавливается_из_base32()
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i * 7);
        }

        var fingerprint = KeyFingerprint.Create(key);
        var body = fingerprint[KeyFingerprint.Prefix.Length..];

        Assert.Equal(key, Hashing.Base32Decode(body));
        Assert.Equal(12, KeyFingerprint.Short(fingerprint).Length);
    }

    [Fact]
    public void Идентикон_детерминирован_и_не_пуст()
    {
        var key = new byte[32];
        Array.Fill(key, (byte)42);

        var first = Identicon.FromPublicKey(key);
        var second = Identicon.FromPublicKey(key);

        Assert.Equal(first.ForegroundHex, second.ForegroundHex);
        Assert.Equal(first.BackgroundHex, second.BackgroundHex);
        Assert.StartsWith("#", first.ForegroundHex, StringComparison.Ordinal);
        Assert.Equal(Identicon.GridSize, first.Cells.GetLength(0));
    }
}