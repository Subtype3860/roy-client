namespace Roy.Core.Calls;

/// <summary>
/// Топики сигналинга звонка (§8.3): каждый узел слушает свой «входящий» топик,
/// а сигналы адресуются по идентификатору пира получателя.
/// Так вызываемый узнаёт о звонке без предварительного знакомства с адресом пира.
/// </summary>
public static class CallTopic
{
    /// <summary>Префикс канала входящих звонков.</summary>
    public const string InboxPrefix = "call-inbox-";

    /// <summary>Канал входящих звонков узла с указанным идентификатором пира.</summary>
    public static string Inbox(string peerId) => InboxPrefix + (peerId ?? string.Empty);

    /// <summary>Является ли канал входящим топиком звонка.</summary>
    public static bool IsInbox(string? channelId)
        => !string.IsNullOrEmpty(channelId)
            && channelId.StartsWith(InboxPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Идентификатор пира из мультиадреса: последний сегмент «/p2p/…».
    /// Пустая строка — адрес не содержит идентификатора пира.
    /// </summary>
    public static string PeerIdOf(string? multiaddress)
    {
        if (string.IsNullOrWhiteSpace(multiaddress))
        {
            return string.Empty;
        }

        var parts = multiaddress.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length - 1; i > 0; i--)
        {
            if (string.Equals(parts[i - 1], "p2p", StringComparison.Ordinal))
            {
                return parts[i];
            }
        }

        return string.Empty;
    }
}
