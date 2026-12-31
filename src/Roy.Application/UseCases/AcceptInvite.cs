using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Приём инвайта канала (CH-04) и подписка на него (CH-02).
/// Приложение проверяет формат, подпись и срок; некорректный или просроченный инвайт отклоняется.
/// Одноразовое приглашение автора (AU-03) привязывается к устройству при первой активации.
/// </summary>
public sealed class AcceptInvite
{
    private readonly ILocalStore _store;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;
    private readonly IIdentityVault? _vault;
    private readonly INetworkSyncTransport? _network;
    private readonly ISyncTransport? _transport;

    public AcceptInvite(
        ILocalStore store,
        IEd25519Signer signer,
        IClock clock,
        IIdentityVault? vault = null,
        INetworkSyncTransport? network = null,
        ISyncTransport? transport = null)
    {
        _store = store;
        _signer = signer;
        _clock = clock;
        _vault = vault;
        _network = network;
        _transport = transport ?? network;
    }

    public async Task<InviteResult> RunAsync(string link, CancellationToken cancellationToken = default)
    {
        if (!ChannelInvite.TryParse(link, out var invite, out var error) || invite is null)
        {
            return new InviteResult(false, error ?? "Некорректный инвайт.");
        }

        // Подпись инвайта проверяется ключом владельца канала из самого инвайта (§8.1).
        if (!invite.VerifySignature(_signer, invite.OwnerEd25519))
        {
            return new InviteResult(false, "Подпись инвайта неверна.");
        }

        if (invite.IsExpired(_clock.UtcNow))
        {
            return new InviteResult(false, "Срок действия инвайта истёк.");
        }

        // Манифест приходит в самом инвайте и проверяется подписью владельца (CH-04, §8.1).
        if (!invite.TryGetManifest(_signer, out var candidate, out var candidateSignature, out var manifestError)
            || candidate is null)
        {
            return new InviteResult(false, manifestError ?? "Манифест канала не получен.");
        }

        // Манифест канала принимается по правилам конфликтов: ключ владельца закреплён в channelId (§5.4).
        var trusted = await _store.LoadManifestAsync(invite.Channel, cancellationToken).ConfigureAwait(false);
        var trustedSignature = await _store.LoadManifestSignatureAsync(invite.Channel, cancellationToken).ConfigureAwait(false);
        var boundOwnerKey = trusted?.Owner.Ed25519PublicKey ?? invite.OwnerEd25519;
        var resolution = ManifestConflictResolver.Resolve(trusted, candidate, boundOwnerKey, trustedSignature, candidateSignature);
        if (!resolution.IsAccepted)
        {
            return new InviteResult(false, "Манифест из инвайта отклонён: " + resolution.Reason);
        }

        if (resolution.Kind == ManifestResolutionKind.Applied)
        {
            await _store.SaveManifestAsync(candidate, candidateSignature ?? Array.Empty<byte>(), cancellationToken).ConfigureAwait(false);
        }

        // Подписка сохраняется локально и не требует сети (CH-02, CH-03).
        await _store.SubscribeAsync(invite.Channel, cancellationToken).ConfigureAwait(false);

        // Точки входа из инвайта добавляются в сетевой узел: инвайт самодостаточен (§8.1).
        AddEntryPoints(invite.EntryPoints);

        if (string.Equals(invite.Kind, ChannelInvite.KindAuthor, StringComparison.Ordinal))
        {
            return await AcceptAuthorInviteAsync(invite, cancellationToken).ConfigureAwait(false);
        }

        return new InviteResult(true, null, invite.Channel, invite.Name, invite.EntryPoints);
    }

    /// <summary>
    /// Активация одноразового приглашения автора (AU-03): приглашение привязывается к устройству,
    /// повторное использование, передача и просроченная ссылка отклоняются.
    /// </summary>
    private async Task<InviteResult> AcceptAuthorInviteAsync(ChannelInvite invite, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(invite.Nonce))
        {
            return new InviteResult(false, "Приглашение автора должно содержать одноразовый идентификатор.");
        }

        if (_vault is null)
        {
            return new InviteResult(false, "Личность устройства недоступна.");
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        // Приглашение уже активировано этим или другим устройством — повторное использование отклоняется.
        var activations = await _store.LoadInviteActivationsAsync(invite.Channel, cancellationToken).ConfigureAwait(false);
        foreach (var activation in activations)
        {
            if (!string.Equals(activation.Nonce, invite.Nonce, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(activation.Device, identity.Fingerprint, StringComparison.Ordinal))
            {
                return new InviteResult(false, "Приглашение уже активировано этим устройством.");
            }

            return new InviteResult(false, "Приглашение уже активировано другим устройством.");
        }

        var grant = await _store.LoadAuthorInviteAsync(invite.Nonce, cancellationToken).ConfigureAwait(false);
        if (grant is not null && grant.Used)
        {
            return new InviteResult(false, "Приглашение уже использовано.");
        }

        await _store.SaveInviteActivationAsync(
            new InviteActivation(invite.Nonce, invite.Channel, identity.Fingerprint, _clock.UtcNow),
            cancellationToken).ConfigureAwait(false);

        // Запись об активации уходит в сеть: другие устройства видят, что приглашение
        // уже привязано, и отклоняют его повторное использование (AU-03).
        await PublishActivationAsync(invite, identity, cancellationToken).ConfigureAwait(false);

        if (grant is not null)
        {
            await _store.UpdateAuthorInviteAsync(
                grant with { BoundDevice = identity.Fingerprint, Used = true },
                cancellationToken).ConfigureAwait(false);
        }

        return new InviteResult(true, null, invite.Channel, invite.Name, invite.EntryPoints)
        {
            Kind = invite.Kind,
            Role = invite.Role,
            Nonce = invite.Nonce,
            Device = identity.Fingerprint,
        };
    }

    /// <summary>Публикация записи об активации приглашения (AU-03).</summary>
    private async Task PublishActivationAsync(
        ChannelInvite invite,
        Identity identity,
        CancellationToken cancellationToken)
    {
        if (_transport is null)
        {
            return;
        }

        var evt = new ChannelEvent
        {
            Type = EventTypes.AuthorInviteActivation,
            Channel = invite.Channel,
            Author = identity.Fingerprint,
            Epoch = invite.Epoch,
            Lamport = await _store.NextLamportAsync(invite.Channel, cancellationToken).ConfigureAwait(false),
            Parents = [],
            CreatedAt = _clock.UtcNow,
            Body = new JsonObject
            {
                ["nonce"] = invite.Nonce,
                ["device"] = identity.Fingerprint,
            },
        };

        var signed = EventSigning.Sign(evt, _signer, identity.Keys.Ed25519SecretKey, identity.Keys.Ed25519PublicKey);
        await _transport.PublishAsync(signed, cancellationToken).ConfigureAwait(false);
    }

    private void AddEntryPoints(IReadOnlyList<string> entryPoints)
    {
        if (_network is null)
        {
            return;
        }

        foreach (var entry in entryPoints)
        {
            _network.AddPeer(entry);
        }
    }
}

public sealed record InviteResult(
    bool Accepted,
    string? Error,
    string? ChannelId = null,
    string? ChannelName = null,
    IReadOnlyList<string>? EntryPoints = null)
{
    /// <summary>Вид принятого приглашения.</summary>
    public string? Kind { get; init; }

    /// <summary>Роль, выданная приглашением.</summary>
    public string? Role { get; init; }

    /// <summary>Одноразовый идентификатор приглашения.</summary>
    public string? Nonce { get; init; }

    /// <summary>Устройство, к которому привязано приглашение.</summary>
    public string? Device { get; init; }
}
