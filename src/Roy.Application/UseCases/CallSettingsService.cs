using Roy.Application.Abstractions;
using Roy.Core.Calls;

namespace Roy.Application.UseCases;

/// <summary>Результат сохранения настроек звонков: что сохранено и какие адреса отброшены.</summary>
public sealed record CallSettingsSaveResult(CallSettings Settings, IReadOnlyList<string> Rejected);

/// <summary>
/// Настройки звонков (ST-01, CA-05, CA-10): адреса STUN/TURN и режим «всегда через TURN».
/// Настройки хранятся локально и применяются к каждому звонку, поэтому смена TURN
/// действует без перезапуска приложения. Адреса из запуска (--turn=, переменные
/// окружения) остаются в силе: пользователь дополняет их, а не заменяет.
/// </summary>
public sealed class CallSettingsService : ICallIceProvider
{
    /// <summary>Ключ настройки с адресами STUN и TURN в локальном хранилище.</summary>
    public const string IceServersSettingKey = "calls.iceServers";

    /// <summary>Ключ настройки «всегда через TURN» в локальном хранилище.</summary>
    public const string AlwaysUseTurnSettingKey = "calls.alwaysUseTurn";

    private readonly ILocalStore _store;
    private readonly CallIceSettings _defaults;

    public CallSettingsService(ILocalStore store, CallIceSettings defaults)
    {
        _store = store;
        _defaults = defaults ?? CallIceSettings.Empty;

        // Адреса из запуска действуют сразу: сохранённые пользователем добавляются к ним.
        Current = _defaults;
    }

    /// <summary>Настройки ICE, действующие прямо сейчас: сервис звонка читает их перед звонком.</summary>
    public CallIceSettings Current { get; private set; } = CallIceSettings.Empty;

    /// <summary>
    /// Читает сохранённые настройки и готовит их к применению. Вызывается при старте:
    /// после этого новый звонок идёт с указанными пользователем адресами.
    /// </summary>
    public async Task<CallSettings> InitializeAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _store.GetSettingAsync(IceServersSettingKey, cancellationToken).ConfigureAwait(false);
        var parsed = CallIceSettings.ParseText(stored, out _);
        var alwaysTurn = await ReadFlagAsync(AlwaysUseTurnSettingKey, cancellationToken).ConfigureAwait(false);

        var merged = Merge(_defaults.Servers, parsed.Servers);
        var hasTurn = HasTurn(merged);

        // Режим «всегда через TURN» без адреса TURN не включается: иначе кандидатов
        // не будет вовсе, и звонок не состоится (CA-05, CA-10).
        Current = new CallIceSettings(merged, hasTurn, alwaysTurn && hasTurn);

        return new CallSettings(merged, alwaysTurn);
    }

    /// <summary>
    /// Сохраняет настройки звонков. Неверные адреса отбрасываются и называются поимённо:
    /// молча выбросить адрес нельзя, иначе звонок не установится без объяснения (CA-05).
    /// </summary>
    public async Task<CallSettingsSaveResult> SaveAsync(
        string? serversText,
        bool alwaysUseTurn,
        CancellationToken cancellationToken = default)
    {
        var parsed = CallIceSettings.ParseText(serversText, out var rejected);

        await _store
            .SetSettingAsync(IceServersSettingKey, string.Join('\n', parsed.Servers), cancellationToken)
            .ConfigureAwait(false);

        await _store
            .SetSettingAsync(AlwaysUseTurnSettingKey, alwaysUseTurn ? "1" : "0", cancellationToken)
            .ConfigureAwait(false);

        var merged = Merge(_defaults.Servers, parsed.Servers);
        var hasTurn = HasTurn(merged);

        Current = new CallIceSettings(merged, hasTurn, alwaysUseTurn && hasTurn);

        return new CallSettingsSaveResult(new CallSettings(merged, alwaysUseTurn), rejected);
    }

    /// <summary>Адреса запуска и адреса пользователя: повторы убираются, порядок сохраняется.</summary>
    private static IReadOnlyList<string> Merge(IReadOnlyList<string> defaults, IReadOnlyList<string> user)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var server in defaults.Concat(user))
        {
            if (seen.Add(server))
            {
                merged.Add(server);
            }
        }

        return merged;
    }

    /// <summary>Есть ли среди адресов TURN: без него соединение через NAT невозможно (CA-05).</summary>
    private static bool HasTurn(IReadOnlyList<string> servers)
        => servers.Any(server => server.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)
            || server.StartsWith("turns:", StringComparison.OrdinalIgnoreCase));

    private async Task<bool> ReadFlagAsync(string key, CancellationToken cancellationToken)
    {
        var value = await _store.GetSettingAsync(key, cancellationToken).ConfigureAwait(false);
        return string.Equals(value, "1", StringComparison.Ordinal);
    }
}
