using System.Security.Cryptography;
using Roy.Application.Abstractions;
using Roy.Core.Identity;
using Sodium;

namespace Roy.Infrastructure.Crypto;

/// <summary>Генерация пар ключей Ed25519 (подпись) и X25519 (шифрование) — §5.3.</summary>
public sealed class SodiumKeyGenerator : IKeyGenerator
{
    static SodiumKeyGenerator()
    {
        SodiumCore.Init();
    }

    public IdentityKeyPair Generate()
    {
        var ed = PublicKeyAuth.GenerateKeyPair();
        var x25519Secret = RandomNumberGenerator.GetBytes(ScalarMult.ScalarBytes);
        var x25519Public = ScalarMult.Base(x25519Secret);

        return new IdentityKeyPair(
            ed.PublicKey,
            ed.PrivateKey,
            x25519Public,
            x25519Secret);
    }
}