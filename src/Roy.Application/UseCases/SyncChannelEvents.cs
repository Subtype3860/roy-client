using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Limits;
using Roy.Core.Media;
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
    private readonly JournalSegments? _segments;
    private readonly PublishManifest? _publishManifest;
    private readonly MediaExchange? _media;
    private readonly MediaPolicyEngine? _policy;

    /// <summary>
    /// Время последнего поиска указателей по каналу: поиск в DHT идёт не каждый
    /// раз, иначе молчащий узел задерживает синхронизацию (§8.6).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _dhtLookups = new(StringComparer.Ordinal);

    /// <summary>Минимальный интервал между поисками указателей в DHT по одному каналу.</summary>
    private static readonly TimeSpan DhtLookupInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Время последнего запроса манифеста по каналу: манифест меняется редко,
    /// поэтому искать его в DHT чаще раза в минуту незачем (§8.6).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _manifestLookups = new(StringComparer.Ordinal);

    /// <summary>Минимальный интервал между запросами манифеста канала.</summary>
    private static readonly TimeSpan ManifestLookupInterval = TimeSpan.FromMinutes(1);

    public SyncChannelEvents(
        ILocalStore store,
        ISyncTransport transport,
        IEd25519Signer signer,
        IClock clock,
        INetworkSyncTransport? network = null,
        JournalSegments? segments = null,
        PublishManifest? publishManifest = null,
        MediaExchange? media = null,
        MediaPolicyEngine? policy = null)
    {
        _store = store;
        _transport = transport;
        _signer = signer;
        _clock = clock;
        _network = network;
        _segments = segments;
        _publishManifest = publishManifest;
        _media = media;
        _policy = policy;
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

        await FindSegmentsAsync(report, cancellationToken).ConfigureAwait(false);
        await ResolveManifestAsync(report, cancellationToken).ConfigureAwait(false);

        return report;
    }

    /// <summary>
    /// Ищет указатели на сегменты журнала в DHT и запрашивает недостающие
    /// сегменты у пиров (§5.5, §8.2, шаг 2 и шаг 4).
    /// </summary>
    private async Task FindSegmentsAsync(SyncReport report, CancellationToken cancellationToken)
    {
        if (_network is null)
        {
            return;
        }

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!ShouldSearchDht(channelId))
            {
                continue;
            }

            IReadOnlyList<SegmentPointer> pointers;
            try
            {
                pointers = await _network.FindSegmentPointersAsync(channelId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // DHT недоступен: синхронизация продолжается по gossip.
                continue;
            }

            foreach (var pointer in pointers)
            {
                // Указатель чужого канала не принимается: указатели недоверенные.
                if (!string.Equals(pointer.Channel, channelId, StringComparison.Ordinal))
                {
                    report.Rejected++;
                    report.Rejections.Add("segment-pointer-foreign-channel");
                    continue;
                }

                if (await _store.LoadSegmentAsync(pointer.SegmentHash, cancellationToken).ConfigureAwait(false) is not null)
                {
                    continue;
                }

                // Содержимое забирается прямо из DHT по хешу (§5.11).
                var content = await _network.DownloadSegmentAsync(pointer.SegmentHash, cancellationToken).ConfigureAwait(false);
                if (content is not null)
                {
                    await AcceptSegmentAsync(channelId, pointer, content, report, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Не нашлось — содержимое просят у соседей (§8.2, шаг 4).
                await _network.PublishMessageAsync(
                    new SyncMessage(
                        SyncMessageKinds.SegmentRequest,
                        channelId,
                        new JsonObject { ["hash"] = pointer.SegmentHash }),
                    cancellationToken).ConfigureAwait(false);

                report.SegmentRequests++;
            }
        }
    }

    /// <summary>
    /// Запрос манифеста канала в DHT и у провайдера манифеста (§8.2, шаг 0 и шаг 4).
    /// Владелец публикует манифест в DHT и остаётся его провайдером, поэтому
    /// подписчик получает актуальный состав авторов без прямого контакта с автором.
    /// Манифест из сети недоверенный: подпись сверяется ключом владельца,
    /// закреплённым в локально принятом манифесте.
    /// </summary>
    private async Task ResolveManifestAsync(SyncReport report, CancellationToken cancellationToken)
    {
        if (_network is null)
        {
            return;
        }

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!ShouldResolveManifest(channelId))
            {
                continue;
            }

            // Без доверенного манифеста DHT-манифест принять нельзя: канал неизвестен.
            var trusted = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
            if (trusted is null)
            {
                continue;
            }

            byte[]? content;
            try
            {
                content = await _network.DownloadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // DHT недоступен: манифест придёт по gossip или по запросу провайдеру.
                content = null;
            }

            if (content is null || content.Length == 0)
            {
                await RequestManifestFromProvidersAsync(channelId, report, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await ApplyManifestBytesAsync(channelId, content, trusted, report, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Проверка и применение манифеста, полученного из DHT (§5.4, §8.2, шаг 4):
    /// подпись сверяется ключом владельца, конфликт эпох разрешается по общим правилам.
    /// </summary>
    private async Task ApplyManifestBytesAsync(
        string channelId,
        byte[] content,
        ChannelManifest trusted,
        SyncReport report,
        CancellationToken cancellationToken)
    {
        // Манифест из сети: битый JSON и повторяющиеся ключи — отказ (AC-13).
        var json = JsonRead.ParseObject(content);
        if (json is null)
        {
            report.Rejections.Add("manifest-malformed");
            return;
        }

        if (json is null || !SignedEvent.TryFromWire(json, out var evt, out _) || evt is null)
        {
            report.Rejections.Add("manifest-malformed");
            return;
        }

        var candidate = ManifestDocument.Parse(evt);
        if (candidate is null)
        {
            report.Rejections.Add("manifest-malformed");
            return;
        }

        if (!string.Equals(candidate.Channel, channelId, StringComparison.Ordinal))
        {
            report.Rejections.Add("manifest-foreign-channel");
            return;
        }

        var boundOwnerKey = trusted.Owner.Ed25519PublicKey;
        if (!ManifestDocument.Verify(evt, _signer, boundOwnerKey))
        {
            report.Rejections.Add("manifest-bad-signature");
            return;
        }

        var trustedSignature = await _store.LoadManifestSignatureAsync(channelId, cancellationToken).ConfigureAwait(false);
        var resolution = ManifestConflictResolver.Resolve(trusted, candidate, boundOwnerKey, trustedSignature, evt.Signature);
        if (resolution.Kind != ManifestResolutionKind.Applied)
        {
            return;
        }

        await _store.SaveManifestAsync(candidate, evt.Signature, cancellationToken).ConfigureAwait(false);
        report.ManifestsApplied++;
    }

    /// <summary>
    /// Запрос манифеста у провайдеров, найденных в DHT (§8.2, шаг 0): если значение
    /// манифеста в хранилище DHT недоступно, провайдер всё ещё известен.
    /// </summary>
    private async Task RequestManifestFromProvidersAsync(
        string channelId,
        SyncReport report,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> providers;
        try
        {
            providers = await _network!.FindManifestProvidersAsync(channelId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        if (providers.Count == 0)
        {
            return;
        }

        // Мы сами провайдер этого манифеста: запрашивать его у себя незачем.
        if (providers.Contains(_network.PeerId, StringComparer.Ordinal))
        {
            return;
        }

        await _network.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.ManifestRequest, channelId, new JsonObject()),
            cancellationToken).ConfigureAwait(false);
        report.ManifestRequests++;
    }

    /// <summary>Ответ на запрос манифеста: владелец публикует свой манифест в топик (§8.2, шаг 0).</summary>
    private async Task HandleManifestRequestAsync(SyncMessage message, SyncReport report, CancellationToken cancellationToken)
    {
        if (_publishManifest is null || string.IsNullOrEmpty(message.Channel))
        {
            return;
        }

        // Отвечает только владелец канала: у него и есть актуальный манифест.
        if (await _publishManifest.RunAsync(message.Channel, cancellationToken).ConfigureAwait(false))
        {
            report.ManifestsAnswered++;
        }
    }

    /// <summary>Поиск манифеста идёт не каждый раз: манифест меняется редко (§8.6).</summary>
    private bool ShouldResolveManifest(string channelId)
    {
        var now = _clock.UtcNow;

        if (_manifestLookups.TryGetValue(channelId, out var last) && now - last < ManifestLookupInterval)
        {
            return false;
        }

        _manifestLookups[channelId] = now;
        return true;
    }

    /// <summary>
    /// Поиск указателей в DHT идёт не каждый раз: узел, который не отвечает,
    /// не должен задерживать синхронизацию каждый проход (§8.6).
    /// </summary>
    private bool ShouldSearchDht(string channelId)
    {
        var now = _clock.UtcNow;

        if (_dhtLookups.TryGetValue(channelId, out var last) && now - last < DhtLookupInterval)
        {
            return false;
        }

        _dhtLookups[channelId] = now;
        return true;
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

        // Сегменты журнала публикуются вместе с событиями: без них догоняющий
        // пир не узнает, какую историю канала качать (§5.11).
        published += await PublishSegmentsAsync(cancellationToken).ConfigureAwait(false);

        return published;
    }

    /// <summary>
    /// Публикует сегменты журнала (§5.11, §8.2, шаг 2): содержимое уходит в DHT
    /// по хешу, головы канала и указатели на сегменты — тоже в DHT.
    /// </summary>
    public async Task<int> PublishSegmentsAsync(CancellationToken cancellationToken = default)
    {
        if (_network is null || _segments is null)
        {
            return 0;
        }

        var published = 0;
        var blocks = await _store.LoadBlocksAsync(cancellationToken).ConfigureAwait(false);

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false))
        {
            // Заблокированный канал не публикуется (CH-08).
            if (BlockPolicy.IsBlocked(blocks, channelId))
            {
                continue;
            }

            var events = (await _store.LoadEventsAsync(channelId, cancellationToken).ConfigureAwait(false))
                .Where(stored => !stored.Archived)
                .Select(stored => stored.Event)
                .ToArray();

            if (events.Length == 0)
            {
                continue;
            }

            var segments = _segments.Build(channelId, events, _clock.UtcNow);
            var pointers = new List<SegmentPointer>();

            foreach (var segment in segments)
            {
                var content = segment.Encode();
                var pointer = JournalSegments.PointerOf(segment);

                await _store.SaveSegmentAsync(channelId, pointer.SegmentHash, content, cancellationToken).ConfigureAwait(false);
                await _network.PublishSegmentAsync(pointer, content, cancellationToken).ConfigureAwait(false);

                pointers.Add(pointer);
                published++;
            }

            var heads = new ChannelHeads(
                channelId,
                JournalSegments.ComputeHeads(events),
                pointers,
                _clock.UtcNow);

            await _network.PublishChannelHeadsAsync(heads, cancellationToken).ConfigureAwait(false);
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

            case SyncMessageKinds.Segment:
                await HandleSegmentAsync(message, report, cancellationToken).ConfigureAwait(false);
                break;

            case SyncMessageKinds.SegmentRequest:
                await HandleSegmentRequestAsync(message, report, cancellationToken).ConfigureAwait(false);
                break;

            case SyncMessageKinds.ManifestRequest:
                await HandleManifestRequestAsync(message, report, cancellationToken).ConfigureAwait(false);
                break;

            case SyncMessageKinds.Media:
                // Сообщения раздачи забирает тот же цикл: общая очередь сообщений одна,
                // и без передачи их дальше куски раздачи пропадали бы (AC-03).
                if (_media is not null)
                {
                    await _media.HandleMessageAsync(message, cancellationToken).ConfigureAwait(false);
                }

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

        // Комментарий к новости с закрытыми комментариями не принимается и не
        // ретранслируется: запрет подписан вместе с новостью (CM-03).
        if (string.Equals(evt.Type, EventTypes.PostComment, StringComparison.Ordinal))
        {
            var postId = evt.Payload["postId"]?.GetValue<string>();
            if (string.IsNullOrEmpty(postId))
            {
                report.Rejected++;
                report.Rejections.Add("comment-malformed");
                return;
            }

            var post = await _store.LoadEventAsync(postId, cancellationToken).ConfigureAwait(false);
            if (!CommentPolicy.AreAllowed(post?.Event.Payload))
            {
                report.Rejected++;
                report.Rejections.Add("comment-disabled");
                return;
            }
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

            // Новость с закрытыми комментариями снимает ранее принятые комментарии (CM-03).
            if (string.Equals(evt.Type, EventTypes.PostCreate, StringComparison.Ordinal)
                && !CommentPolicy.AreAllowed(evt.Payload))
            {
                await _store.DeleteCommentsAsync(evt.Channel, evt.Id, cancellationToken).ConfigureAwait(false);
            }

            if (string.Equals(evt.Type, EventTypes.ChannelCover, StringComparison.Ordinal))
            {
                await ApplyCoverAsync(evt, report, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                ScheduleMediaFetch(evt, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Приём обложки канала (§5.11, экран 06): обложку публикует владелец,
    /// файл обложки докачивается у пиров по описанию раздачи.
    /// </summary>
    private async Task ApplyCoverAsync(SignedEvent evt, SyncReport report, CancellationToken cancellationToken)
    {
        var manifest = await _store.LoadManifestAsync(evt.Channel, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            report.Rejected++;
            report.Rejections.Add("cover-unknown-channel");
            return;
        }

        // Обложка — право владельца канала: авторы публикуют посты, но не обложку.
        if (!manifest.IsOwnerKey(evt.Author))
        {
            report.Rejected++;
            report.Rejections.Add("cover-not-owner");
            return;
        }

        var cover = MediaAttachment.FromEvent(evt.Payload)
            .FirstOrDefault(attachment => string.Equals(attachment.Kind, MediaKinds.Photo, StringComparison.Ordinal));

        if (cover is null)
        {
            report.Rejected++;
            report.Rejections.Add("cover-malformed");
            return;
        }

        await _store.SaveChannelCoverAsync(
            evt.Channel,
            evt.Id,
            cover.ToJson().ToJsonString(),
            cancellationToken).ConfigureAwait(false);

        report.CoversApplied++;
        ScheduleMediaFetch(evt, cancellationToken);
    }

    /// <summary>
    /// Докачка медиа поста: файл берётся у пиров по описанию раздачи из подписанного
    /// события (§8.5, шаг 3). Загрузка идёт в фоне и не задерживает синхронизацию.
    /// </summary>
    private void ScheduleMediaFetch(SignedEvent evt, CancellationToken cancellationToken)
    {
        if (_media is null)
        {
            return;
        }

        if (!string.Equals(evt.Type, EventTypes.PostCreate, StringComparison.Ordinal)
            && !string.Equals(evt.Type, EventTypes.ChannelCover, StringComparison.Ordinal))
        {
            return;
        }

        var attachments = MediaAttachment.FromEvent(evt.Payload);
        if (attachments.Count == 0)
        {
            return;
        }

        var channelId = evt.Channel;

        _ = Task.Run(
            async () =>
            {
                // Автозагрузка выключена: файл скачивается только по запросу
                // пользователя, когда он открывает видео (MD-03, MD-06).
                if (_policy is not null)
                {
                    var settings = await _policy.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
                    if (!settings.AutoDownload)
                    {
                        return;
                    }
                }

                foreach (var attachment in attachments)
                {
                    try
                    {
                        await _media.FetchAttachmentAsync(channelId, attachment, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Ошибка сети не должна ронять синхронизацию: файл докачается позже.
                    }
                }
            },
            CancellationToken.None);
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

    /// <summary>
    /// Приём сегмента журнала (§5.11): содержимое недоверенное, поэтому сначала
    /// сверяется идентификатор, потом канал и подписи каждого события.
    /// </summary>
    private async Task HandleSegmentAsync(SyncMessage message, SyncReport report, CancellationToken cancellationToken)
    {
        if (_segments is null)
        {
            return;
        }

        var hash = message.Payload["hash"]?.GetValue<string>();
        var torrent = message.Payload["torrent"]?.GetValue<string>();
        var data = message.Payload["data"]?.GetValue<string>();

        if (string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(data))
        {
            report.Rejected++;
            report.Rejections.Add("segment-malformed");
            return;
        }

        byte[] content;
        try
        {
            content = Convert.FromBase64String(data);
        }
        catch (FormatException)
        {
            report.Rejected++;
            report.Rejections.Add("segment-malformed");
            return;
        }

        // Идентификатор сегмента — это хеш его содержимого (§5.11).
        if (!string.Equals(Hashing.Sha256Hex(content), hash, StringComparison.Ordinal))
        {
            report.Rejected++;
            report.Rejections.Add("segment-hash-mismatch");
            return;
        }

        // Упаковку сверяем по инфохэшу: упаковка одна и та же у всех пиров.
        var expectedTorrent = string.IsNullOrEmpty(torrent)
            ? SegmentTorrent.Pack(content).Infohash
            : torrent;

        var pointer = new SegmentPointer(
            message.Channel,
            hash,
            expectedTorrent,
            [],
            0,
            content.LongLength,
            DateTimeOffset.UnixEpoch);

        await AcceptSegmentAsync(message.Channel, pointer, content, report, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Приём сегмента журнала (§5.11): содержимое недоверенное, поэтому сначала
    /// сверяются идентификатор и упаковка, потом канал и подписи каждого события.
    /// </summary>
    private async Task AcceptSegmentAsync(
        string channelId,
        SegmentPointer pointer,
        byte[] content,
        SyncReport report,
        CancellationToken cancellationToken)
    {
        if (_segments is null)
        {
            return;
        }

        if (!string.Equals(Hashing.Sha256Hex(content), pointer.SegmentHash, StringComparison.Ordinal))
        {
            report.Rejected++;
            report.Rejections.Add("segment-hash-mismatch");
            return;
        }

        if (!SegmentTorrent.TryVerify(content, pointer.TorrentHash, out var torrentError))
        {
            report.Rejected++;
            report.Rejections.Add(torrentError ?? "segment-torrent-mismatch");
            return;
        }

        if (!JournalSegment.TryDecode(content, out var segment, out var error) || segment is null)
        {
            report.Rejected++;
            report.Rejections.Add("segment-" + (error ?? "malformed"));
            return;
        }

        if (!string.Equals(segment.Channel, channelId, StringComparison.Ordinal))
        {
            report.Rejected++;
            report.Rejections.Add("segment-foreign-channel");
            return;
        }

        var check = await _segments.VerifyAsync(segment, cancellationToken).ConfigureAwait(false);
        foreach (var rejection in check.Rejections)
        {
            report.Rejections.Add(rejection);
        }

        foreach (var evt in check.Accepted)
        {
            await SaveAsync(evt, cancellationToken).ConfigureAwait(false);
            report.Accepted++;
        }

        await _store.SaveSegmentAsync(segment.Channel, pointer.SegmentHash, content, cancellationToken).ConfigureAwait(false);
        report.SegmentsReceived++;
    }

    /// <summary>Запрос сегмента: отдаём сохранённый сегмент пиру (§8.2, шаг 4).</summary>
    private async Task HandleSegmentRequestAsync(SyncMessage message, SyncReport report, CancellationToken cancellationToken)
    {
        if (_network is null)
        {
            return;
        }

        var hash = message.Payload["hash"]?.GetValue<string>();
        if (string.IsNullOrEmpty(hash))
        {
            return;
        }

        var content = await _store.LoadSegmentAsync(hash, cancellationToken).ConfigureAwait(false);
        if (content is null)
        {
            return;
        }

        await _network.PublishMessageAsync(
            new SyncMessage(
                SyncMessageKinds.Segment,
                message.Channel,
                new JsonObject
                {
                    ["hash"] = hash,
                    ["torrent"] = SegmentTorrent.Pack(content).Infohash,
                    ["data"] = Convert.ToBase64String(content),
                }),
            cancellationToken).ConfigureAwait(false);

        report.SegmentsAnswered++;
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

    /// <summary>Принятые обложки канала (§5.11, экран 06).</summary>
    public int CoversApplied { get; set; }

    /// <summary>Запросы манифеста у провайдеров из DHT (§8.2, шаг 0).</summary>
    public int ManifestRequests { get; set; }

    /// <summary>Отданные по запросу манифесты (§8.2, шаг 0).</summary>
    public int ManifestsAnswered { get; set; }

    /// <summary>Отправленные запросы недостающих данных (§8.2, шаг 4).</summary>
    public int RequestsSent { get; set; }

    /// <summary>Отданные по запросу события (§8.2, шаг 4).</summary>
    public int RequestsAnswered { get; set; }

    /// <summary>Запрошенные сегменты журнала по указателям из DHT (§8.2, шаг 4).</summary>
    public int SegmentRequests { get; set; }

    /// <summary>Принятые сегменты журнала (§5.11).</summary>
    public int SegmentsReceived { get; set; }

    /// <summary>Отданные по запросу сегменты журнала (§8.2, шаг 4).</summary>
    public int SegmentsAnswered { get; set; }

    public IList<string> Rejections { get; } = [];
}
