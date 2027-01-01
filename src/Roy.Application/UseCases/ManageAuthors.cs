using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Limits;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Управление составом авторов канала (AU-02, AU-05).
/// Манифест — подписанный документ владельца, ключ которого закреплён в идентификаторе канала (§5.4),
/// поэтому изменение состава выпускает новую эпоху и подписывается ключом владельца.
/// Владелец не может быть исключён через интерфейс команды.
/// </summary>
public sealed class ManageAuthors
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;
    private readonly INetworkSyncTransport? _network;
    private readonly BlockChannel _blocks;

    public ManageAuthors(
        ILocalStore store,
        IIdentityVault vault,
        IEd25519Signer signer,
        IClock clock,
        INetworkSyncTransport? network = null,
        BlockChannel? blocks = null)
    {
        _store = store;
        _vault = vault;
        _signer = signer;
        _clock = clock;
        _network = network;
        _blocks = blocks ?? new BlockChannel(store, clock);
    }

    /// <summary>Добавляет автора в состав канала с указанной ролью (AU-02).</summary>
    public Task<RosterResult> AddAuthorAsync(string channelId, string authorKey, string role, CancellationToken cancellationToken = default)
        => ApplyAsync(channelId, authorKey, string.Empty, role, Exclude: false, cancellationToken);

    /// <summary>
    /// Добавляет автора вместе с ключом X25519 (AU-02, DM-02): без этого ключа
    /// владелец не сможет зашифровать переписку с автором — конверт просто некуда шифровать.
    /// </summary>
    public Task<RosterResult> AddAuthorAsync(
        string channelId,
        string authorKey,
        string authorX25519Key,
        string role,
        CancellationToken cancellationToken = default)
        => ApplyAsync(channelId, authorKey, authorX25519Key, role, Exclude: false, cancellationToken);

    /// <summary>Исключает автора из состава: новая эпоха манифеста (AU-05).</summary>
    public Task<RosterResult> ExcludeAuthorAsync(string channelId, string authorKey, CancellationToken cancellationToken = default)
        => ApplyAsync(channelId, authorKey, string.Empty, role: null, Exclude: true, cancellationToken);

    /// <summary>Меняет роль автора (AU-02): управляет только владелец.</summary>
    public Task<RosterResult> SetRoleAsync(string channelId, string authorKey, string role, CancellationToken cancellationToken = default)
    {
        if (!ChannelRoles.IsKnown(role))
        {
            return Task.FromResult(new RosterResult(false, "Неизвестная роль."));
        }

        return ApplyAsync(channelId, authorKey, string.Empty, role, Exclude: false, cancellationToken);
    }

    private async Task<RosterResult> ApplyAsync(
        string channelId,
        string authorKey,
        string authorX25519Key,
        string? role,
        bool Exclude,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(authorKey))
        {
            return new RosterResult(false, "Пустой ключ автора.");
        }

        var manifest = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            return new RosterResult(false, "Канал не найден.");
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var callerRole = manifest.RoleOf(identity.Fingerprint);

        if (Exclude && manifest.IsOwnerKey(authorKey))
        {
            return new RosterResult(false, "Владелец не может быть исключён через интерфейс команды (AU-02).");
        }

        // Манифест подписывает владелец: его ключ закреплён в идентификаторе канала (§5.4).
        if (!manifest.IsOwnerKey(identity.Fingerprint))
        {
            if (Exclude && ChannelRoles.CanExclude(callerRole))
            {
                // Администратор исключает автора локально: события автора не принимаются и не ретранслируются.
                await _blocks.RunAsync(BlockKinds.Author, authorKey, cancellationToken).ConfigureAwait(false);
                return new RosterResult(false, "Исключение зафиксировано локально; новую эпоху манифеста выпускает владелец.");
            }

            if (ChannelRoles.CanManageRoles(callerRole))
            {
                return new RosterResult(false, "Составом и ролями управляет владелец канала (AU-02).");
            }

            return new RosterResult(false, "Недостаточно прав для изменения состава канала.");
        }

        var authors = manifest.Authors.ToList();
        var index = authors.FindIndex(a => string.Equals(a.Ed25519PublicKey, authorKey, StringComparison.Ordinal));

        if (Exclude)
        {
            if (index < 0)
            {
                return new RosterResult(false, "Автор не найден в составе канала.");
            }

            authors.RemoveAt(index);
        }
        else
        {
            var newRole = role ?? ManifestRoles.Author;
            if (!ChannelRoles.IsKnown(newRole))
            {
                return new RosterResult(false, "Неизвестная роль.");
            }

            if (index >= 0)
            {
                // Ключ X25519 обновляется, только если он известен: смена роли не должна
                // стирать ключ, по которому владелец пишет автору.
                authors[index] = string.IsNullOrEmpty(authorX25519Key)
                    ? authors[index] with { Role = newRole }
                    : authors[index] with { Role = newRole, X25519PublicKey = authorX25519Key };
            }
            else
            {
                if (authors.Count >= ProtocolLimits.MaxAuthorsInManifest)
                {
                    return new RosterResult(false, $"Состав ограничен {ProtocolLimits.MaxAuthorsInManifest} авторами (§4.4).");
                }

                authors.Add(new ManifestAuthor(authorKey, authorX25519Key, newRole));
            }
        }

        var updated = manifest with
        {
            Epoch = manifest.Epoch + 1,
            Authors = authors,
            CreatedAt = _clock.UtcNow,
        };

        var signed = ManifestDocument.Sign(updated, _signer, identity.Keys.Ed25519SecretKey, identity.Keys.Ed25519PublicKey);
        await _store.SaveManifestAsync(updated, signed.Signature, cancellationToken).ConfigureAwait(false);

        // Исключённый автор: ранее сохранённые записи помечаются как архив (AU-05).
        if (Exclude)
        {
            await _store.ArchiveAuthorEventsAsync(channelId, authorKey, cancellationToken).ConfigureAwait(false);
        }

        if (_network is not null)
        {
            await _network.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Event, channelId, signed.ToJson()),
                cancellationToken).ConfigureAwait(false);
        }

        return new RosterResult(true, null, updated.Epoch, authors.Count);
    }
}

public sealed record RosterResult(
    bool Applied,
    string? Error,
    int Epoch = 0,
    int Authors = 0);
