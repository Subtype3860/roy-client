using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Сегменты журнала (§5.11): события канала упаковываются в неизменяемые сегменты,
/// сегменты публикуются по указателям в DHT, а получатель проверяет каждое событие,
/// его подпись и принадлежность каналу до сохранения.
/// </summary>
public sealed class JournalSegments
{
    private readonly ILocalStore _store;
    private readonly IEd25519Signer _signer;

    public JournalSegments(ILocalStore store, IEd25519Signer signer)
    {
        _store = store;
        _signer = signer;
    }

    /// <summary>
    /// Упаковывает события канала в сегменты: не больше 500 событий и 256 КБ на сегмент.
    /// События внутри сегмента идут в порядке lamport.
    /// </summary>
    public IReadOnlyList<JournalSegment> Build(
        string channelId,
        IReadOnlyList<SignedEvent> events,
        DateTimeOffset createdAt)
    {
        var segments = new List<JournalSegment>();
        var batch = new List<SignedEvent>();
        var size = 0;

        // Порядок событий внутри сегмента — по lamport, иначе по идентификатору.
        // Иначе сегмент одного и того же журнала отличался бы у разных пиров (§5.11).
        var ordered = events
            .OrderBy(evt => evt.Payload["lamport"]?.GetValue<long>() ?? 0)
            .ThenBy(evt => evt.Id, StringComparer.Ordinal)
            .ToArray();

        foreach (var evt in ordered)
        {
            var bytes = CanonicalJson.Serialize(evt.ToJson());

            if (batch.Count > 0
                && (batch.Count >= JournalSegment.MaxEventCount || size + bytes.Length > JournalSegment.MaxSizeBytes))
            {
                segments.Add(Compose(channelId, batch, createdAt));
                batch = [];
                size = 0;
            }

            batch.Add(evt);
            size += bytes.Length;
        }

        if (batch.Count > 0)
        {
            segments.Add(Compose(channelId, batch, createdAt));
        }

        return segments;
    }

    /// <summary>
    /// Указатель на сегмент: он публикуется в DHT (§5.5, §8.2).
    /// Указатель несёт инфохэш торрента — по нему проверяется упаковка сегмента.
    /// </summary>
    public static SegmentPointer PointerOf(JournalSegment segment)
    {
        var content = segment.Encode();
        var pack = SegmentTorrent.Pack(content);

        return new SegmentPointer(
            segment.Channel,
            segment.ContentHash,
            pack.Infohash,
            segment.HeadIds(),
            segment.Events.Count,
            content.Length,
            segment.CreatedAt);
    }

    /// <summary>
    /// Головы канала: события, на которые не ссылается ни одно другое событие.
    /// По ним пир догоняет журнал (§5.11, §8.2, шаг 3).
    /// </summary>
    public static IReadOnlyList<string> ComputeHeads(IReadOnlyList<SignedEvent> events)
    {
        var parents = new HashSet<string>(StringComparer.Ordinal);

        foreach (var evt in events)
        {
            if (evt.Payload["parents"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    var parent = node?.GetValue<string>();
                    if (!string.IsNullOrEmpty(parent))
                    {
                        parents.Add(parent);
                    }
                }
            }
        }

        return events
            .Where(evt => !parents.Contains(evt.Id))
            .Select(evt => evt.Id)
            .ToList();
    }

    /// <summary>
    /// Проверяет полученный сегмент: канал, разбор событий, подпись и роль автора.
    /// Возвращает принятые события и причины отказа: контейнер не доверенный (§5.11).
    /// </summary>
    public async Task<SegmentCheck> VerifyAsync(JournalSegment segment, CancellationToken cancellationToken = default)
    {
        var accepted = new List<SignedEvent>();
        var rejections = new List<string>();
        var manifest = await _store.LoadManifestAsync(segment.Channel, cancellationToken).ConfigureAwait(false);

        if (manifest is null)
        {
            return new SegmentCheck([], ["segment-unknown-channel"]);
        }

        foreach (var bytes in segment.Events)
        {
            SignedEvent? evt;
            try
            {
                var json = JsonSerializer.Deserialize<JsonObject>(bytes);
                var error = "malformed";

                if (json is null || !SignedEvent.TryFromWire(json, out evt, out error))
                {
                    rejections.Add("segment-bad-event: " + (error ?? "malformed"));
                    continue;
                }
            }
            catch (JsonException)
            {
                rejections.Add("segment-bad-json");
                continue;
            }

            if (evt is null)
            {
                rejections.Add("segment-bad-event");
                continue;
            }

            if (!string.Equals(evt.Channel, segment.Channel, StringComparison.Ordinal))
            {
                // Событие чужого канала в сегменте не принимается (§5.11).
                rejections.Add("segment-foreign-event");
                continue;
            }

            var decision = InboundEventPolicy.Evaluate(evt, manifest, _signer, isKnownEvent: true, hasEquivocation: false, hasCycle: false);
            if (decision is InboundDecision.Accepted or InboundDecision.AcceptedNotDisplayed)
            {
                accepted.Add(evt);
            }
            else
            {
                rejections.Add("segment-event-" + decision);
            }
        }

        return new SegmentCheck(accepted, rejections);
    }

    /// <summary>
    /// Собирает сегмент из событий: головы — те события, на которые не ссылается
    /// ни одно другое событие сегмента.
    /// </summary>
    private static JournalSegment Compose(string channelId, IReadOnlyList<SignedEvent> events, DateTimeOffset createdAt)
    {
        var heads = ComputeHeads(events)
            .Select(id => Encoding.UTF8.GetBytes(id))
            .ToList();

        return new JournalSegment(
            JournalSegment.CurrentVersion,
            channelId,
            events.Select(evt => CanonicalJson.Serialize(evt.ToJson())).ToList(),
            heads,
            createdAt);
    }
}

/// <summary>Результат проверки сегмента: принятые события и причины отказа.</summary>
public sealed record SegmentCheck(IReadOnlyList<SignedEvent> Accepted, IReadOnlyList<string> Rejections)
{
    /// <summary>Сегмент принят целиком: ни одного отказа.</summary>
    public bool IsAccepted => Rejections.Count == 0;
}
