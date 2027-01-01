using Roy.Core.Calls;

namespace Roy.Desktop;

/// <summary>
/// Адреса STUN/TURN из командной строки и переменных окружения (CA-05).
/// Перечень внешних сервисов указан в документации: клиент не ходит наруку без спроса.
/// </summary>
internal static class IceOptions
{
    public const string StunVariable = "ROY_STUN";

    public const string TurnVariable = "ROY_TURN";

    /// <summary>Собирает настройки из аргументов --stun= и --turn= и переменных окружения.</summary>
    public static CallIceSettings Parse(string[] args, out IReadOnlyList<string> rejected)
    {
        var raw = new List<string>();

        foreach (var arg in args)
        {
            if (arg.StartsWith("--stun=", StringComparison.OrdinalIgnoreCase))
            {
                raw.Add(arg["--stun=".Length..]);
            }
            else if (arg.StartsWith("--turn=", StringComparison.OrdinalIgnoreCase))
            {
                raw.Add(arg["--turn=".Length..]);
            }
        }

        raw.AddRange(Split(Environment.GetEnvironmentVariable(StunVariable)));
        raw.AddRange(Split(Environment.GetEnvironmentVariable(TurnVariable)));

        return CallIceSettings.Parse(raw, out rejected);
    }

    private static IEnumerable<string> Split(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
