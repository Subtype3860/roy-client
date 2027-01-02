namespace Roy.Core.Calls;

/// <summary>
/// Настройки ICE для звонка (CA-05): адреса STUN/TURN и признак наличия TURN.
/// Без TURN соединение через NAT не устанавливается — об этом клиент сообщает прямо.
/// </summary>
public sealed record CallIceSettings(IReadOnlyList<string> Servers, bool HasTurn, bool RelayOnly = false)
{
    /// <summary>Пустые настройки: только прямые соединения.</summary>
    public static CallIceSettings Empty { get; } = new(Array.Empty<string>(), false);

    /// <summary>
    /// Разбирает адреса ICE: «stun:host:port», «stuns:host:port», «turn:host:port»,
    /// «turn:user:password@host:port», «turns:host:port». Некорректные адреса
    /// отбрасываются и возвращаются отдельно, чтобы клиент сообщил о них.
    /// </summary>
    public static CallIceSettings Parse(IEnumerable<string> raw, out IReadOnlyList<string> rejected)
    {
        var servers = new List<string>();
        var invalid = new List<string>();
        var hasTurn = false;

        foreach (var item in raw)
        {
            var value = item?.Trim() ?? string.Empty;
            if (value.Length == 0)
            {
                continue;
            }

            if (!TryParseServer(value, out var isTurn))
            {
                invalid.Add(value);
                continue;
            }

            servers.Add(value);
            hasTurn |= isTurn;
        }

        rejected = invalid;
        return new CallIceSettings(servers, hasTurn);
    }

    /// <summary>
    /// Разбирает список адресов из текста настроек: по одному в строке либо через «;».
    /// Пустые строки пропускаются, неверные адреса возвращаются отдельно,
    /// чтобы пользователь увидел, что именно отброшено.
    /// </summary>
    public static CallIceSettings ParseText(string? text, out IReadOnlyList<string> rejected)
    {
        var raw = (text ?? string.Empty).Split(
            ['\r', '\n', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return Parse(raw, out rejected);
    }

    /// <summary>Разбирает адрес ICE: схема, необязательные учётные данные, хост и порт.</summary>
    private static bool TryParseServer(string value, out bool isTurn)
    {
        isTurn = false;

        var colon = value.IndexOf(':');
        if (colon <= 0)
        {
            return false;
        }

        var scheme = value[..colon];
        if (!scheme.Equals("stun", StringComparison.OrdinalIgnoreCase)
            && !scheme.Equals("stuns", StringComparison.OrdinalIgnoreCase)
            && !scheme.Equals("turn", StringComparison.OrdinalIgnoreCase)
            && !scheme.Equals("turns", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        isTurn = scheme.Equals("turn", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("turns", StringComparison.OrdinalIgnoreCase);

        var rest = value[(colon + 1)..];
        var at = rest.LastIndexOf('@');
        if (at >= 0)
        {
            rest = rest[(at + 1)..];
        }

        var portSeparator = rest.LastIndexOf(':');
        if (portSeparator <= 0)
        {
            return false;
        }

        var host = rest[..portSeparator];
        var port = rest[(portSeparator + 1)..];

        return host.Length > 0
            && int.TryParse(port, out var portNumber)
            && portNumber is > 0 and <= 65535;
    }
}
