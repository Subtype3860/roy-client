using Roy.Core.Limits;

namespace Roy.Application.UseCases;

/// <summary>
/// Родители нового события: головы канала (§5.11) с ограничением §4.4 —
/// не больше 64 ссылок. Без ограничения канал с большим числом голов
/// перестаёт публиковать: событие не помещается в 512 КБ.
/// </summary>
internal static class ChannelParents
{
    /// <summary>Ограничивает список голов лимитом parents[] (§4.4).</summary>
    public static IReadOnlyList<string> Limit(IReadOnlyList<string> heads)
        => heads.Count <= ProtocolLimits.MaxParents
            ? heads
            : heads.Take(ProtocolLimits.MaxParents).ToArray();

    /// <summary>
    /// Родители комментария: головы канала и сама новость. Новость входит
    /// в родителей, поэтому на неё резервируется одно место (§4.4).
    /// </summary>
    public static IReadOnlyList<string> WithPost(IReadOnlyList<string> heads, string postId)
    {
        var limit = Math.Max(ProtocolLimits.MaxParents - 1, 0);
        var parents = new List<string>(Math.Min(heads.Count, limit) + 1);

        foreach (var head in heads)
        {
            if (parents.Count >= limit)
            {
                break;
            }

            parents.Add(head);
        }

        if (!string.IsNullOrEmpty(postId) && !parents.Contains(postId, StringComparer.Ordinal))
        {
            parents.Add(postId);
        }

        return parents;
    }
}
