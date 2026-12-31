using System.Security.Cryptography;
using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Одноразовая ссылка-приглашение автора (AU-03): срок 24 часа — окно активации, первая успешная
/// активация привязывает приглашение к устройству. Создать может владелец или администратор.
/// </summary>
public sealed class CreateAuthorInvite
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;
    private readonly INetworkSyncTransport? _network;

    public CreateAuthorInvite(
        ILocalStore store,
        IIdentityVault vault,
        IEd25519Signer signer,
        IClock clock,
        INetworkSyncTransport? network = null)
    {
        _store = store;
        _vault = vault;
        _signer = signer;
        _clock = clock;
        _network = network;
    }

    public async Task<AuthorInviteResult> RunAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var manifest = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            return new AuthorInviteResult(false, "Канал не найден.");
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var role = manifest.RoleOf(identity.Fingerprint);
        if (!ChannelRoles.CanInvite(role))
        {
            return new AuthorInviteResult(false, "Создавать приглашения могут владелец и администратор канала.");
        }

        var nonce = Hashing.Base64Url(RandomNumberGenerator.GetBytes(16));
        var expiresAt = _clock.UtcNow + ChannelInvite.AuthorInviteLifetime;

        var entryPoints = new List<string>();
        if (_network is not null && !string.IsNullOrEmpty(_network.ListenAddress))
        {
            entryPoints.Add(_network.ListenAddress);
        }

        var manifestSignature = await _store.LoadManifestSignatureAsync(channelId, cancellationToken).ConfigureAwait(false);
        if (manifestSignature is null || manifestSignature.Length == 0)
        {
            return new AuthorInviteResult(false, "Манифест канала не подписан владельцем.");
        }

        // Приглашение самодостаточно: несёт подписанный манифест и точки входа (CH-04, §8.1).
        var invite = ChannelInvite.FromManifest(
            manifest,
            manifestSignature,
            entryPoints,
            expiresAt,
            singleUse: true,
            kind: ChannelInvite.KindAuthor,
            nonce: nonce,
            role: ManifestRoles.Author);

        // Подпись — личным ключом владельца канала: инвайт самодостаточен (§8.1).
        var signed = invite.Sign(_signer, identity.Keys.Ed25519SecretKey, identity.Keys.Ed25519PublicKey);

        await _store.SaveAuthorInviteAsync(
            new AuthorInviteGrant(
                nonce,
                channelId,
                manifest.Epoch,
                ManifestRoles.Author,
                identity.Fingerprint,
                BoundDevice: null,
                Used: false,
                _clock.UtcNow,
                expiresAt),
            cancellationToken).ConfigureAwait(false);

        return new AuthorInviteResult(true, null, signed.ToUri(), nonce, expiresAt);
    }
}

public sealed record AuthorInviteResult(
    bool Created,
    string? Error,
    string? Link = null,
    string? Nonce = null,
    DateTimeOffset ExpiresAt = default);
