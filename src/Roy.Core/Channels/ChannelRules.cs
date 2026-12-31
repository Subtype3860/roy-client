using Roy.Core.Protocol;

namespace Roy.Core.Channels;

public enum ManifestResolutionKind
{
    Applied,
    Unchanged,
    Conflict,
    Rejected,
}

public sealed record ManifestResolution(ManifestResolutionKind Kind, string Reason, int Epoch)
{
    public bool IsAccepted => Kind is ManifestResolutionKind.Applied or ManifestResolutionKind.Unchanged;
}

/// <summary>Правила разрешения конфликтов манифестов (§5.4).</summary>
public static class ManifestConflictResolver
{
    public const string ReasonOwnerMismatch = "owner-mismatch";
    public const string ReasonEpochConflict = "equal-epoch-different-signature";
    public const string ReasonStale = "stale-epoch";
    public const string ReasonApplied = "applied";

    /// <summary>
    /// Разрешение конфликта манифестов (§5.4).
    /// 1) Бо́льшая эпоха при том же владельце — манифест применяется.
    /// 2) Равная эпоха и разные подписи владельца — конфликт, применяется последний доверенный.
    /// 3) Ключ владельца не совпадает с закреплённым в channelId — отклоняется как захват канала.
    /// </summary>
    /// <param name="trustedSignature">Подпись доверенного манифеста; null — подпись неизвестна.</param>
    /// <param name="candidateSignature">Подпись проверяемого манифеста; null — подпись неизвестна.</param>
    public static ManifestResolution Resolve(
        ChannelManifest? trusted,
        ChannelManifest candidate,
        string boundOwnerKey,
        byte[]? trustedSignature = null,
        byte[]? candidateSignature = null)
    {
        if (!string.Equals(candidate.Owner.Ed25519PublicKey, boundOwnerKey, StringComparison.Ordinal))
        {
            return new ManifestResolution(ManifestResolutionKind.Rejected, ReasonOwnerMismatch, candidate.Epoch);
        }

        if (trusted is null)
        {
            return new ManifestResolution(ManifestResolutionKind.Applied, ReasonApplied, candidate.Epoch);
        }

        if (candidate.Epoch > trusted.Epoch)
        {
            return new ManifestResolution(ManifestResolutionKind.Applied, ReasonApplied, candidate.Epoch);
        }

        if (candidate.Epoch < trusted.Epoch)
        {
            return new ManifestResolution(ManifestResolutionKind.Rejected, ReasonStale, candidate.Epoch);
        }

        var sameOwner = string.Equals(trusted.Owner.Ed25519PublicKey, candidate.Owner.Ed25519PublicKey, StringComparison.Ordinal);

        // Равная эпоха: разные подписи владельца — конфликт (§5.4, правило 2).
        if (sameOwner && trustedSignature is not null && candidateSignature is not null)
        {
            return trustedSignature.SequenceEqual(candidateSignature)
                ? new ManifestResolution(ManifestResolutionKind.Unchanged, ReasonApplied, candidate.Epoch)
                : new ManifestResolution(ManifestResolutionKind.Conflict, ReasonEpochConflict, candidate.Epoch);
        }

        // Подписи неизвестны: сравниваем содержимое манифестов.
        if (sameOwner && AreEquivalent(trusted, candidate))
        {
            return new ManifestResolution(ManifestResolutionKind.Unchanged, ReasonApplied, candidate.Epoch);
        }

        return new ManifestResolution(ManifestResolutionKind.Conflict, ReasonEpochConflict, candidate.Epoch);
    }

    /// <summary>
    /// Структурное сравнение манифестов: состав авторов сравнивается по элементам,
    /// а не по ссылке на список — иначе одинаковые манифесты выглядят конфликтующими.
    /// </summary>
    private static bool AreEquivalent(ChannelManifest a, ChannelManifest b)
    {
        if (!string.Equals(a.Channel, b.Channel, StringComparison.Ordinal)
            || a.V != b.V
            || a.Epoch != b.Epoch
            || !string.Equals(a.Owner.Ed25519PublicKey, b.Owner.Ed25519PublicKey, StringComparison.Ordinal)
            || !string.Equals(a.Owner.X25519PublicKey, b.Owner.X25519PublicKey, StringComparison.Ordinal)
            || !string.Equals(a.Name, b.Name, StringComparison.Ordinal)
            || !string.Equals(a.Description, b.Description, StringComparison.Ordinal)
            || !string.Equals(a.IdenticonSeed, b.IdenticonSeed, StringComparison.Ordinal)
            || !string.Equals(a.Posting, b.Posting, StringComparison.Ordinal)
            || a.Authors.Count != b.Authors.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Authors.Count; i++)
        {
            if (!string.Equals(a.Authors[i].Ed25519PublicKey, b.Authors[i].Ed25519PublicKey, StringComparison.Ordinal)
                || !string.Equals(a.Authors[i].X25519PublicKey, b.Authors[i].X25519PublicKey, StringComparison.Ordinal)
                || !string.Equals(a.Authors[i].Role, b.Authors[i].Role, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Порядок ленты (§5.4): effectiveCreatedAt = min(createdAt, receivedAt + 5 минут).</summary>
public static class FeedOrdering
{
    public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);

    public static DateTimeOffset EffectiveCreatedAt(DateTimeOffset createdAt, DateTimeOffset receivedAt, out bool suspiciousTime)
    {
        var ceiling = receivedAt + MaxFutureSkew;
        suspiciousTime = createdAt > ceiling;
        return suspiciousTime ? ceiling : createdAt;
    }
}

/// <summary>DAG журнала канала: хранение событий, поиск отсутствующих родителей, поиск циклов.</summary>
public sealed class ChannelDag
{
    private readonly Dictionary<string, ChannelEvent> _events = new(StringComparer.Ordinal);

    public int Count => _events.Count;

    public IReadOnlyCollection<ChannelEvent> Events => _events.Values;

    /// <summary>Добавляет событие; повтор с тем же id, но иным телом — конфликт (§5.3).</summary>
    public bool TryAdd(ChannelEvent evt, out string? error)
    {
        error = null;
        if (_events.TryGetValue(evt.Id, out var existing))
        {
            if (existing == evt)
            {
                return false;
            }

            error = "equivocation";
            return false;
        }

        _events[evt.Id] = evt;
        return true;
    }

    public bool Contains(string id) => _events.ContainsKey(id);

    public IReadOnlyList<string> MissingParents(ChannelEvent evt)
        => evt.Parents.Where(parent => !_events.ContainsKey(parent)).ToArray();

    /// <summary>Проверяет достижимость родителей и отсутствие циклов.</summary>
    public bool HasCycle(ChannelEvent evt)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new HashSet<string>(StringComparer.Ordinal);
        return HasCycleCore(evt, visited, stack);
    }


    /// <summary>
    /// Статическая проверка цикла в parents[]: событие не должно ссылаться само на себя
    /// и не должно достигать себя через цепочку родителей (§5.11).
    /// </summary>
    public static bool HasCycle(
        string eventId,
        IReadOnlyList<string> parents,
        Func<string, IReadOnlyList<string>> parentLookup)
    {
        if (parents.Any(p => string.Equals(p, eventId, StringComparison.Ordinal)))
        {
            return true;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new HashSet<string>(StringComparer.Ordinal);
        return HasCycleCore(eventId, parents, parentLookup, visited, stack);
    }

    private static bool HasCycleCore(
        string eventId,
        IReadOnlyList<string> parents,
        Func<string, IReadOnlyList<string>> parentLookup,
        HashSet<string> visited,
        HashSet<string> stack)
    {
        foreach (var parentId in parents)
        {
            if (string.Equals(parentId, eventId, StringComparison.Ordinal))
            {
                return true;
            }

            if (!stack.Add(parentId))
            {
                return true;
            }

            if (!visited.Add(parentId))
            {
                stack.Remove(parentId);
                continue;
            }

            var grandParents = parentLookup(parentId);
            if (HasCycleCore(eventId, grandParents, parentLookup, visited, stack))
            {
                return true;
            }

            stack.Remove(parentId);
        }

        return false;
    }

    private bool HasCycleCore(ChannelEvent evt, HashSet<string> visited, HashSet<string> stack)
    {
        if (!stack.Add(evt.Id))
        {
            return true;
        }

        if (!visited.Add(evt.Id))
        {
            stack.Remove(evt.Id);
            return false;
        }

        foreach (var parentId in evt.Parents)
        {
            if (!_events.TryGetValue(parentId, out var parent))
            {
                continue;
            }

            if (HasCycleCore(parent, visited, stack))
            {
                return true;
            }
        }

        stack.Remove(evt.Id);
        return false;
    }
}