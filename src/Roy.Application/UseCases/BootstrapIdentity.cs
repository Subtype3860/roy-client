using Roy.Application.Abstractions;
using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Первый запуск: ключи устройства, личный канал и подписанный манифест (ID-01, AU-01, §8.2 шаг 0).
/// </summary>
public sealed class BootstrapIdentity
{
    private readonly IIdentityVault _vault;
    private readonly ILocalStore _store;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;

    public BootstrapIdentity(IIdentityVault vault, ILocalStore store, IEd25519Signer signer, IClock clock)
    {
        _vault = vault;
        _store = store;
        _signer = signer;
        _clock = clock;
    }

    public async Task<BootstrapResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        var existing = await _store.LoadManifestAsync(identity.ChannelId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return new BootstrapResult(identity, existing, Created: false);
        }

        var manifest = new ChannelManifest(
            identity.ChannelId,
            ProtocolVersion.Current,
            Epoch: 1,
            Owner: new ManifestOwner(
                ToKeyString(identity.Keys.Ed25519PublicKey),
                ToKeyString(identity.Keys.X25519PublicKey)),
            Name: "Мой канал",
            Description: "Личный канал устройства.",
            IdenticonSeed: identity.Fingerprint,
            Authors:
            [
                new ManifestAuthor(
                    ToKeyString(identity.Keys.Ed25519PublicKey),
                    ToKeyString(identity.Keys.X25519PublicKey),
                    ManifestRoles.Owner)
            ],
            Posting: ChannelManifest.DefaultPostingPolicy,
            CreatedAt: _clock.UtcNow);

        // Манифест — событие channel.manifest: подпись с доменом типа (§5.3, §5.11).
        var signed = ManifestDocument.Sign(
            manifest,
            _signer,
            identity.Keys.Ed25519SecretKey,
            identity.Keys.Ed25519PublicKey);

        await _store.SaveManifestAsync(manifest, signed.Signature, cancellationToken).ConfigureAwait(false);
        await _store.SubscribeAsync(identity.ChannelId, cancellationToken).ConfigureAwait(false);

        return new BootstrapResult(identity, manifest, Created: true);
    }

    /// <summary>Публичный ключ в виде строки «ed25519:&lt;base32&gt;» (§5.3).</summary>
    internal static string ToKeyString(byte[] publicKey) => KeyFingerprint.Create(publicKey);
}

public sealed record BootstrapResult(Identity Identity, ChannelManifest Manifest, bool Created);
