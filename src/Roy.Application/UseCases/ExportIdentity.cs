using System.Text;
using Roy.Application.Abstractions;
using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Экспорт личности устройства в двух частях (ID-05): часть 1 — ключ, часть 2 — подпись владельца.
/// Перенос только по явному действию пользователя, без сервера и без мнемонической фразы.
/// </summary>
public sealed class ExportIdentity
{
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;

    public ExportIdentity(IIdentityVault vault, IEd25519Signer signer, IClock clock)
    {
        _vault = vault;
        _signer = signer;
        _clock = clock;
    }

    /// <param name="passphrase">Кодовая фраза для защиты секрета; пусто — без шифрования.</param>
    public async Task<IdentityTransferParts> RunAsync(string? passphrase = null, CancellationToken cancellationToken = default)
    {
        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        var part = new IdentityKeyPart(
            ProtocolVersion.Current,
            identity.ChannelId,
            identity.Fingerprint,
            identity.Keys.Ed25519PublicKey,
            identity.Keys.X25519PublicKey,
            identity.Keys.Ed25519SecretKey,
            identity.Keys.X25519SecretKey,
            _clock.UtcNow);

        var keyUri = IdentityTransfer.BuildKeyUri(part, passphrase);
        if (!IdentityTransfer.TryGetKeyToken(keyUri, out var token, out var error) || token is null)
        {
            throw new InvalidOperationException(error ?? "Не удалось собрать часть 1 переноса.");
        }

        // Часть 2 — подпись владельца над частью 1.
        var signature = _signer.Sign(
            IdentityTransfer.SigningInput(token),
            identity.Keys.Ed25519SecretKey,
            identity.Keys.Ed25519PublicKey);

        var signatureUri = IdentityTransfer.BuildSignatureUri(signature, identity.Fingerprint);
        return new IdentityTransferParts(keyUri, signatureUri);
    }
}

/// <summary>Две части переноса личности: ключ и подпись владельца.</summary>
public sealed record IdentityTransferParts(string KeyPart, string SignaturePart);
