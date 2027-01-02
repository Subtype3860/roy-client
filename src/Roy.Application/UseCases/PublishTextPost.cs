using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Limits;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Публикация текстовой новости в своём канале (CO-01…CO-04). Автор канала публикует
/// в канале, где он входит в состав авторов; событие подписывается личным ключом автора
/// и несёт эпоху манифеста (AU-04).
/// </summary>
public sealed class PublishTextPost
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;

    public PublishTextPost(ILocalStore store, IIdentityVault vault, IEd25519Signer signer, IClock clock)
    {
        _store = store;
        _vault = vault;
        _signer = signer;
        _clock = clock;
    }

    /// <summary>Публикация в собственном канале устройства.</summary>
    public Task<SignedEvent> RunAsync(string text, CancellationToken cancellationToken = default)
        => PublishAsync(text, null, true, cancellationToken);

    /// <summary>
    /// Публикация с закрытыми комментариями (CM-03): автор может запретить комментарии
    /// к своей новости, запрет подписывается вместе с текстом.
    /// </summary>
    public Task<SignedEvent> RunAsync(string text, bool allowComments, CancellationToken cancellationToken = default)
        => PublishAsync(text, null, allowComments, cancellationToken);

    /// <summary>Публикация в канале, где устройство состоит автором (AU-02).</summary>
    public Task<SignedEvent> RunInChannelAsync(string text, string channelId, CancellationToken cancellationToken = default)
        => PublishAsync(text, channelId, true, cancellationToken);

    /// <summary>Публикация в канале автора с закрытыми комментариями (CM-03).</summary>
    public Task<SignedEvent> RunInChannelAsync(
        string text,
        string channelId,
        bool allowComments,
        CancellationToken cancellationToken = default)
        => PublishAsync(text, channelId, allowComments, cancellationToken);

    private async Task<SignedEvent> PublishAsync(
        string text,
        string? channelId,
        bool allowComments,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Пустая публикация недопустима (CO-01).", nameof(text));
        }

        if (text.Length > ProtocolLimits.MaxPostTextChars)
        {
            throw new ArgumentException($"Текст длиннее {ProtocolLimits.MaxPostTextChars} символов (§4.4).", nameof(text));
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var target = channelId ?? identity.ChannelId;

        var manifest = await _store.LoadManifestAsync(target, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            throw new InvalidOperationException("Канал не найден: манифест отсутствует.");
        }

        // Публиковать может только автор состава текущей эпохи (AU-02, AU-04).
        if (!ChannelRoles.CanPublish(manifest.RoleOf(identity.Fingerprint)))
        {
            throw new InvalidOperationException("Публикация в этом канале запрещена: устройство не входит в состав авторов.");
        }

        var evt = new ChannelEvent
        {
            Type = EventTypes.PostCreate,
            Channel = target,
            Author = identity.Fingerprint,
            Epoch = manifest.Epoch,
            Lamport = await _store.NextLamportAsync(target, cancellationToken).ConfigureAwait(false),
            // Родители — головы канала: журнал остаётся связным (§5.11).
            // Число голов ограничено лимитом parents[] (§4.4).
            Parents = ChannelParents.Limit(
                await _store.LoadChannelHeadsAsync(target, cancellationToken).ConfigureAwait(false)),
            CreatedAt = _clock.UtcNow,
            Body = new JsonObject
            {
                ["text"] = text,
                ["allowComments"] = allowComments,
            },
        };

        var signed = EventSigning.Sign(evt, _signer, identity.Keys.Ed25519SecretKey, identity.Keys.Ed25519PublicKey);

        var signedBytes = signed.SignedBytes;
        if (signedBytes.Length > ProtocolLimits.MaxSignedEventBytes)
        {
            throw new InvalidOperationException("Событие превышает лимит 512 КБ (§4.4).");
        }

        await _store.SaveEventAsync(signed, _clock.MonotonicUtcNow, cancellationToken).ConfigureAwait(false);
        return signed;
    }
}
