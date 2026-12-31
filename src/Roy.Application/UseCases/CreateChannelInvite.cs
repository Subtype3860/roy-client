using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Приглашение на подписку в канал (CH-04, §8.1): самодостаточная ссылка с подписанным
/// манифестом канала и точками входа. Нужна, чтобы второй экземпляр приложения вошёл
/// в канал и встретился с вызывающим в одном топике сигналинга звонка.
/// </summary>
public sealed class CreateChannelInvite
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;

    public CreateChannelInvite(ILocalStore store, IIdentityVault vault, IEd25519Signer signer, IClock clock)
    {
        _store = store;
        _vault = vault;
        _signer = signer;
        _clock = clock;
    }

    /// <summary>
    /// Создаёт подписанную ссылку-приглашение в канал. Подпись ставит владелец канала (§8.1),
    /// поэтому инвайт создаётся только устройством, которому принадлежит канал.
    /// </summary>
    public async Task<ChannelInvite?> RunAsync(
        string channelId,
        IReadOnlyList<string> entryPoints,
        string role = ManifestRoles.Author,
        bool singleUse = false,
        CancellationToken cancellationToken = default)
    {
        var manifest = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
        var signature = await _store.LoadManifestSignatureAsync(channelId, cancellationToken).ConfigureAwait(false);
        if (manifest is null || signature is null || signature.Length == 0)
        {
            return null;
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        // Подписать приглашение может только владелец канала (§8.1).
        if (!string.Equals(
                manifest.Owner.Ed25519PublicKey,
                KeyFingerprint.Create(identity.Keys.Ed25519PublicKey),
                StringComparison.Ordinal))
        {
            return null;
        }

        var invite = ChannelInvite.FromManifest(
            manifest,
            signature,
            entryPoints,
            _clock.UtcNow.Add(ChannelInvite.AuthorInviteLifetime),
            singleUse,
            ChannelInvite.KindJoin,
            string.Empty,
            role);

        return invite.Sign(_signer, identity.Keys.Ed25519SecretKey, identity.Keys.Ed25519PublicKey);
    }
}
