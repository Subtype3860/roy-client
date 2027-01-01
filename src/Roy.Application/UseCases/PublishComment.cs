using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Limits;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Публикация комментария к новости (CM-02): отдельное подписанное событие со ссылкой на postId.
/// Комментарий сохраняется локально и отдаётся в сеть при синхронизации.
/// </summary>
public sealed class PublishComment
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;

    public PublishComment(ILocalStore store, IIdentityVault vault, IEd25519Signer signer, IClock clock)
    {
        _store = store;
        _vault = vault;
        _signer = signer;
        _clock = clock;
    }

    /// <summary>Комментарий в собственном канале устройства.</summary>
    public Task<SignedEvent> RunAsync(string postId, string text, CancellationToken cancellationToken = default)
        => PublishAsync(postId, text, null, cancellationToken);

    /// <summary>Комментарий в канале, где устройство состоит автором (AU-02).</summary>
    public Task<SignedEvent> RunInChannelAsync(
        string postId,
        string text,
        string channelId,
        CancellationToken cancellationToken = default)
        => PublishAsync(postId, text, channelId, cancellationToken);

    private async Task<SignedEvent> PublishAsync(string postId, string text, string? channelId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Пустой комментарий недопустим (CM-02).", nameof(text));
        }

        if (text.Length > ProtocolLimits.MaxCommentTextChars)
        {
            throw new ArgumentException(
                $"Комментарий длиннее {ProtocolLimits.MaxCommentTextChars} символов (§4.4).",
                nameof(text));
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var target = channelId ?? identity.ChannelId;

        var manifest = await _store.LoadManifestAsync(target, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            throw new InvalidOperationException("Канал не найден: манифест отсутствует.");
        }

        if (!ChannelRoles.CanPublish(manifest.RoleOf(identity.Fingerprint)))
        {
            throw new InvalidOperationException("Комментарий запрещён: устройство не входит в состав авторов.");
        }

        // Комментарии к новости может закрыть её автор (CM-03): запрет подписан
        // вместе с текстом новости, поэтому его нельзя обойти на устройстве.
        var post = await _store.LoadEventAsync(postId, cancellationToken).ConfigureAwait(false);
        if (!CommentPolicy.AreAllowed(post?.Event.Payload))
        {
            throw new InvalidOperationException("Комментарии к этой новости закрыты автором (CM-03).");
        }

        var evt = new ChannelEvent
        {
            Type = EventTypes.PostComment,
            Channel = target,
            Author = identity.Fingerprint,
            Epoch = manifest.Epoch,
            Lamport = await _store.NextLamportAsync(target, cancellationToken).ConfigureAwait(false),
            // Родители — головы канала и сама новость: комментарий отвечает на пост (§5.11).
            Parents = await BuildParentsAsync(target, postId, cancellationToken).ConfigureAwait(false),
            CreatedAt = _clock.UtcNow,
            Body = new JsonObject
            {
                ["postId"] = postId,
                ["text"] = text,
            },
        };

        var signed = EventSigning.Sign(evt, _signer, identity.Keys.Ed25519SecretKey, identity.Keys.Ed25519PublicKey);

        if (signed.SignedBytes.Length > ProtocolLimits.MaxSignedEventBytes)
        {
            throw new InvalidOperationException("Комментарий превышает лимит 512 КБ (§4.4).");
        }

        await _store.SaveEventAsync(signed, _clock.MonotonicUtcNow, cancellationToken).ConfigureAwait(false);
        return signed;
    }

    /// <summary>
    /// Родители комментария: головы канала и новость, на которую он отвечает.
    /// Новость добавляется, только если она ещё не среди голов.
    /// </summary>
    private async Task<IReadOnlyList<string>> BuildParentsAsync(
        string channelId,
        string postId,
        CancellationToken cancellationToken)
    {
        var heads = await _store.LoadChannelHeadsAsync(channelId, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrEmpty(postId) || heads.Contains(postId, StringComparer.Ordinal))
        {
            return heads;
        }

        var parents = new List<string>(heads) { postId };
        return parents;
    }
}
