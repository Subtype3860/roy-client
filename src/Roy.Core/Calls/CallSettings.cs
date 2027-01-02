namespace Roy.Core.Calls;

/// <summary>
/// Настройки звонков пользователя (ST-01): адреса STUN/TURN и режим «всегда через TURN».
/// Хранятся локально и применяются к каждому звонку, поэтому смена адреса TURN
/// действует без перезапуска приложения (CA-05, CA-10).
/// </summary>
public sealed record CallSettings(IReadOnlyList<string> IceServers, bool AlwaysUseTurn)
{
    /// <summary>Пустые настройки: только прямые соединения.</summary>
    public static CallSettings Empty { get; } = new(Array.Empty<string>(), false);
}
