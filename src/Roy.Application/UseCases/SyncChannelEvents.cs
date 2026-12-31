using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Limits;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Синхронизация журнала (CH-03, AU-04, AU-05, §8.2): приём событий от пиров, проверка подписи,
/// роли и эпохи, сохранение и разрешение конфликтов. Ошибка сети не отменяет подписку.
/// Сеть libp2p: обмен сводками, запрос недостающих родителей и приём манифестов владельца.
/// </summary>
public sealed class SyncChannelEvents
{
    private readonly ILocalStore _store;
    private readonly ISyncTransport _transport;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;
    private readonly INetworkSyncTransport? _network;

    public SyncChannelEvents(
        ILocalStore store,
        ISyncTransport transport,
        IEd25519Signer signer,
        IClock clock,
        INetworkSyncTransport? network = null)
    {
        _store = store;
        _transport = transport;
        _signer = signer;
        _clock = clock;
        _network = network;
    }

    /// <summary>Забирает события из транспорта, проверяет и сохраняет допустимые.</summary>
    public async Task<SyncReport> RunAsync(CancellationToken cancellationToken = default)
    {
        var report = new SyncReport();

        if (!_transport.IsAvailable)
        {
            report.Unavailable = true;
            return report;
        }

        var blocks = await _store.LoadBlocksAsync(cancellationToken).ConfigureAwait(false);

        if (_network is not null)
        {
            foreach (var message in await _network.ReceiveMessagesAsync(cancellationToken).ConfigureAwait(false))
            {
                await HandleMessageAsync(message, blocks, report, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            foreach (var evt in await _transport.ReceiveAsync(cancellationToken).ConfigureAwait(false))
            {
                await HandleEventAsync(evt, blocks, report, cancellationToken).ConfigureAwait(false);
            }
        }

        return report;
    }

    /// <summary>Отдаёт локально сохранённые события подписчиков в сеть (§5.5).</summary>
    public async Task<int> PublishLocalAsync(CancellationToken cancellationToken = default)
    {
        var published = 0;
        var blocks = await _store.LoadBlocksAsync(cancellationToken).ConfigureAwait(false);

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false))
        {
            // Заблокированный канал не ретранслируется (CH-08).
            if (BlockPolicy.IsBlocked(blocks, channelId))
            {
                continue;
            }

            foreach (var stored in await _store.LoadEventsAsync(channelId, cancellationToken).ConfigureAwait(false))
            {
                if (stored.Archived)
                {
                    continue;
                }

                await _transport.PublishAsync(stored.Event, cancellationToken).ConfigureAwait(false);
                published++;
            }
        }

        return published;
    }

    /// <summary>
    /// Обмен сводками (§8.2, шаг 3): публикует список известных идентификаторов событий канала,
    /// чтобы пиры запросили недостающее.
    /// </summary>
    public async Task<int> PublishSummariesAsync(CancellationToken cancellationToken = default)
    {
        if (_network is null)
        {
            return 0;
        }

        var published = 0;
        var blocks = await _store.LoadBlocksAsync(cancellationToken).ConfigureAwait(false);

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (BlockPolicy.IsBlocked(blocks, channelId))
            {
                continue;
            }

            var manifest = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
            var events = await _store.LoadEventsAsync(channelId, cancellationToken).ConfigureAwait(false);

            var ids = events
                .Where(e => !e.Archived)
                .OrderBy(e => e.Event.Payload["lamport"]?.GetValue<long>() ?? 0)
                .TakeLast(ProtocolLimits.MaxEventsPerSegment)
                .Select(e => e.Event.Id)
                .ToArray();

            await _network.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Summary, channelId, BuildSummary(manifest?.Epoch ?? 1, ids)),
                cancellationToken).ConfigureAwait(false);
            published++;
        }

        return published;
    }

    private async Task HandleMessageAsync(
        SyncMessage message,
        IReadOnlyList<ChannelBlock> blocks,
        SyncReport report,
        CancellationToken cancellationToken)
    {
        switch (message.Kind)
        {
            case SyncMessageKinds.Event:
                if (SignedEvent.TryFromWire(message.Payload, out var evt, out _) && evt is not null)
                {
                    await HandleEventAsync(evt, blocks, report, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    report.Rejected++;
                    report.Rejections.Add("malformed-event");
                }

                break;

            case SyncMessageKinds.Summary:
                await HandleSummaryAsync(message, report, cancellationToken).ConfigureAwait(false);
                break;

            case SyncMessageKinds.Request:
                await HandleRequestAsync(message, report, cancellationToken).ConfigureAwait(false);
                break;

            default:
                // Неизвестный вид сообщения игнорируется: формат сообщений не доверенный.
                break;
        }
    }

    private async Task HandleEventAsync(
        SignedEvent evt,
        IReadOnlyList<ChannelBlock> blocks,
        SyncReport report,
        CancellationToken cancellationToken)
    {
        // Блокировка прекращает приём, сохранение и ретрансляцию (CH-08).
        if (BlockPolicy.IsBlocked(blocks, evt.Channel, evt.Author))
        {
            report.Blocked++;
            return;
        }

        if (string.Equals(evt.Type, EventTypes.ChannelManifest, StringComparison.Ordinal))
        {
            await HandleManifestAsync(evt, report, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.Equals(evt.Type, EventTypes.AuthorInviteActivation, StringComparison.Ordinal))
        {
            await HandleInviteActivationAsync(evt, cancellationToken).ConfigureAwait(false);
            report.AcceptedNotDisplayed++;
            return;
        }

        var decision = await EvaluateAsync(evt, cancellationToken).ConfigureAwait(false);
        switch (decision)
        {
            case InboundDecision.Accepted:
                await SaveAsync(evt, cancellationToken).ConfigureAwait(false);
                report.Accepted++;
                break;
            case InboundDecision.AcceptedNotDisplayed:
                await SaveAsync(evt, cancellationToken).ConfigureAwait(false);
                report.AcceptedNotDisplayed++;
                break;
            case InboundDecision.Conflict:
                report.Conflicts++;
                break;
            case InboundDecision.ConflictFork:
                report.Conflicts++;
                report.Rejections.Add("two-active-key-copies");
                break;
            default:
                report.Rejected++;
                report.Rejections.Add(decision.ToString());
                break;
        }

        if (decision is InboundDecision.Accepted or InboundDecision.AcceptedNotDisplayed)
        {
            await RequestMissingParentsAsync(evt, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Приём манифеста владельца (AU-08, §5.4): подпись проверяется ключом, закреплённым
    /// в идентификаторе канала, поэтому смена владельца не принимается.
    /// </summary>
    private async Task HandleManifestAsync(SignedEvent evt, SyncReport report, CancellationToken cancellationToken)
    {
        var candidate = ManifestDocument.Parse(evt);
        if (candidate is null)
        {
            report.Rejected++;
            report.Rejections.Add("manifest-malformed");
            return;
        }

        var trusted = await _store.LoadManifestAsync(evt.Channel, cancellationToken).ConfigureAwait(false);
        if (trusted is null)
        {
            // Манифест неизвестного канала не принимается: подписка только по инвайту (CH-02).
            report.Rejected++;
            report.Rejections.Add("manifest-unknown-channel");
            return;
        }

        var boundOwnerKey = trusted.Owner.Ed25519PublicKey;
        if (!ManifestDocument.Verify(evt, _signer, boundOwnerKey))
        {
            report.Rejected++;
            report.Rejections.Add("manifest-bad-signature");
            return;
        }

        var trustedSignature = await _store.LoadManifestSignatureAsync(evt.Channel, cancellationToken).ConfigureAwait(false);
        var resolution = ManifestConflictResolver.Resolve(trusted, candidate, boundOwnerKey, trustedSignature, evt.Signature);
        switch (resolution.Kind)
        {
            case ManifestResolutionKind.Applied:
                await _store.SaveManifestAsync(candidate, evt.Signature, cancellationToken).ConfigureAwait(false);

                // Исключённый автор: ранее сохранённые записи помечаются как архив (AU-05).
                foreach (var author in trusted.Authors)
                {
                    var still = candidate.Authors.Any(a => string.Equals(a.Ed25519PublicKey, author.Ed25519PublicKey, StringComparison.Ordinal));
                    if (!still)
                    {
                        await _store.ArchiveAuthorEventsAsync(evt.Channel, author.Ed25519PublicKey, cancellationToken).ConfigureAwait(false);
                    }
                }

                report.ManifestsApplied++;
                break;

            case ManifestResolutionKind.Unchanged:
                break;

            default:
                report.Rejected++;
                report.Rejections.Add("manifest-" + resolution.Reason);
                break;
        }
    }

    /// <summary>Учёт активации одноразового приглашения (AU-03).</summary>
    private async Task HandleInviteActivationAsync(SignedEvent evt, CancellationToken cancellationToken)
    {
        var nonce = evt.Payload["nonce"]?.GetValue<string>();
        var device = evt.Payload["device"]?.GetValue<string>();
        if (string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(device))
        {
            return;
        }

        await _store.SaveInviteActivationAsync(
            new InviteActivation(nonce, evt.Channel, device, _clock.UtcNow),
            cancellationToken).ConfigureAwait(false);

        // Выдавший устройство помечает приглашение использованным.
        var grant = await _store.LoadAuthorInviteAsync(nonce, cancellationToken).ConfigureAwait(false);
        if (grant is not null && !grant.Used)
        {
            await _store.UpdateAuthorInviteAsync(
                grant with { Used = true, BoundDevice = device },
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Сводка пира: запрашиваем недостающие идентификаторы (§8.2, шаг 4).</summary>
    private async Task HandleSummaryAsync(SyncMessage message, SyncReport report, CancellationToken cancellationToken)
    {
        if (_network is null)
        {
            return;
        }

        var ids = ReadIds(message.Payload);
        var missing = new List<string>();
        foreach (var id in ids)
        {
            if (await _store.LoadEventAsync(id, cancellationToken).ConfigureAwait(false) is null)
            {
                missing.Add(id);
            }
        }

        if (missing.Count == 0)
        {
            return;
        }

        await _network.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Request, message.Channel, BuildRequest(missing)),
            cancellationToken).ConfigureAwait(false);
        report.RequestsSent += missing.Count;
    }

    /// <summary>Запрос пира: отдаём недостающие события (§8.2, шаг 4).</summary>
    private async Task HandleRequestAsync(SyncMessage message, SyncReport report, CancellationToken cancellationToken)
    {
        if (_network is null)
        {
            return;
        }

        var ids = ReadIds(message.Payload);
        foreach (var id in ids)
        {
            var stored = await _store.LoadEventAsync(id, cancellationToken).ConfigureAwait(false);
            if (stored is null || stored.Archived)
            {
                continue;
            }

            await _network.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Event, message.Channel, stored.Event.ToJson()),
                cancellationToken).ConfigureAwait(false);
            report.RequestsAnswered++;
        }
    }

    /// <summary>Докачка родителей: отсутствующие родители запрашиваются у пиров (§8.2, шаг 4).</summary>
    private async Task RequestMissingParentsAsync(SignedEvent evt, CancellationToken cancellationToken)
    {
        if (_network is null)
        {
            return;
        }

        if (evt.Payload["parents"] is not JsonArray parents)
        {
            return;
        }

        var missing = new List<string>();
        foreach (var node in parents)
        {
            var parentId = node?.GetValue<string>();
            if (string.IsNullOrEmpty(parentId))
            {
                continue;
            }

            if (await _store.LoadEventAsync(parentId, cancellationToken).ConfigureAwait(false) is null)
            {
                missing.Add(parentId);
            }
        }

        if (missing.Count == 0)
        {
            return;
        }

        await _network.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Request, evt.Channel, BuildRequest(missing)),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<InboundDecision> EvaluateAsync(SignedEvent evt, CancellationToken cancellationToken)
    {
        var manifest = await _store.LoadManifestAsync(evt.Channel, cancellationToken).ConfigureAwait(false);
        var existing = await _store.LoadEventAsync(evt.Id, cancellationToken).ConfigureAwait(false);

        var hasEquivocation = existing is not null
            && !string.Equals(existing.Event.Id, evt.Id, StringComparison.Ordinal)
            && !existing.Event.SignedBytes.SequenceEqual(evt.SignedBytes);

        var parents = await _store.LoadParentIdsAsync(evt.Channel, evt.Id, cancellationToken).ConfigureAwait(false);
        var hasCycle = parents.Count > 0 && ChannelDag.HasCycle(
            evt.Id,
            parents,
            id => _store.LoadParentIdsAsync(evt.Channel, id, cancellationToken).GetAwaiter().GetResult());

        // Две активные копии ключа: событие того же автора с тем же lamport, но другим id (§5.4).
        var lamport = evt.Payload["lamport"]?.GetValue<long>() ?? 0;
        var fork = await _store.LoadForkCandidateAsync(evt.Channel, evt.Author, lamport, cancellationToken).ConfigureAwait(false);
        if (fork is not null && !string.Equals(fork.Event.Id, evt.Id, StringComparison.Ordinal))
        {
            return InboundDecision.ConflictFork;
        }

        return InboundEventPolicy.Evaluate(evt, manifest, _signer, isKnownEvent: true, hasEquivocation, hasCycle);
    }

    private async Task SaveAsync(SignedEvent evt, CancellationToken cancellationToken)
    {
        var receivedAt = _clock.MonotonicUtcNow;
        await _store.SaveEventAsync(evt, receivedAt, cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject BuildSummary(int epoch, IReadOnlyList<string> ids)
    {
        var array = new JsonArray(ids.Select(i => (JsonNode?)i).ToArray());
        return new JsonObject
        {
            ["v"] = ProtocolVersion.Current,
            ["epoch"] = epoch,
            ["ids"] = array,
        };
    }

    private static JsonObject BuildRequest(IReadOnlyList<string> ids)
    {
        var array = new JsonArray(ids.Select(i => (JsonNode?)i).ToArray());
        return new JsonObject
        {
            ["v"] = ProtocolVersion.Current,
            ["ids"] = array,
        };
    }

    private static List<string> ReadIds(JsonObject payload)
    {
        var ids = new List<string>();
        if (payload["ids"] is not JsonArray array)
        {
            return ids;
        }

        foreach (var node in array)
        {
            var id = node?.GetValue<string>();
            if (!string.IsNullOrEmpty(id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }
}

public sealed class SyncReport
{
    public int Accepted { get; set; }

    public int AcceptedNotDisplayed { get; set; }

    public int Conflicts { get; set; }

    public int Rejected { get; set; }

    public bool Unavailable { get; set; }

    /// <summary>События, отклонённые из-за блокировки (CH-08).</summary>
    public int Blocked { get; set; }

    /// <summary>Принятые манифесты владельца (AU-08).</summary>
    public int ManifestsApplied { get; set; }

    /// <summary>Отправленные запросы недостающих данных (§8.2, шаг 4).</summary>
    public int RequestsSent { get; set; }

    /// <summary>Отданные по запросу события (§8.2, шаг 4).</summary>
    public int RequestsAnswered { get; set; }

    public IList<string> Rejections { get; } = [];
}
