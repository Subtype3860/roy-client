using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Core.Tests;

/// <summary>
/// Блок публичного ключа устройства (ID-02): разбор и проверка. Блок нужен владельцу
/// канала, чтобы включить автора с ключом X25519 — иначе переписку с ним не зашифровать (DM-02).
/// </summary>
public sealed class PublicKeyBlockTests
{
    [Fact]
    public void Блок_ключа_разбирается_и_сохраняет_оба_ключа()
    {
        var fingerprint = "ed25519:abcdefghijklmnopqrstuvwxyz234567";
        var key = new byte[32];
        key[0] = 0x42;

        var text = PublicKeyBlock.Describe(fingerprint, key);
        var block = PublicKeyBlock.Parse(text);

        Assert.NotNull(block);
        Assert.Equal(fingerprint, block!.Fingerprint);
        Assert.Equal(KeyFingerprint.Create(key), block.X25519PublicKey);
    }

    [Fact]
    public void Один_отпечаток_не_принимается()
    {
        // Без ключа X25519 переписку с автором не зашифровать: блок должен быть понятен сразу.
        Assert.Null(PublicKeyBlock.Parse("ed25519:abcdefghijklmnopqrstuvwxyz234567"));
    }

    [Fact]
    public void Битый_текст_не_принимается()
    {
        Assert.Null(PublicKeyBlock.Parse("{ это не json"));
        Assert.Null(PublicKeyBlock.Parse("{\"v\":1,\"kind\":\"roy.identity.public\"}"));
        Assert.Null(PublicKeyBlock.Parse(string.Empty));
        Assert.Null(PublicKeyBlock.Parse(null));
    }

    [Fact]
    public void Чужой_вид_блока_не_принимается()
    {
        var text = "{\"v\":1,\"kind\":\"roy.transfer.key\",\"fingerprint\":\"ed25519:abc\",\"x25519\":\"AAAA\"}";

        Assert.Null(PublicKeyBlock.Parse(text));
    }

    [Fact]
    public void Ключ_в_не_base64_не_принимается()
    {
        var text = "{\"v\":1,\"kind\":\"roy.identity.public\",\"fingerprint\":\"ed25519:abc\",\"x25519\":\"не-base64\"}";

        Assert.Null(PublicKeyBlock.Parse(text));
    }
}
