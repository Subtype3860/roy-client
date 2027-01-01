using Roy.Application.Abstractions;
using Roy.Platform.Abstractions;

namespace Roy.Application.UseCases;

/// <summary>
/// Фоновый режим: трей, автозапуск и готовность принимать звонки в фоне
/// (CA-06, ST-01, §4.3, Q-09). По умолчанию всё выключено: автозапуск после
/// перезагрузки не включается без явного действия пользователя, а если трей
/// выключен, закрытие окна завершает приложение.
///
/// Настройка хранится локально, поэтому режим переживает перезапуск и не
/// включается сам после перезагрузки, пока пользователь не выбрал его вручную.
/// </summary>
public sealed class BackgroundMode
{
    /// <summary>Ключ настройки фонового режима (трей) в локальном хранилище.</summary>
    public const string TraySettingKey = "background.tray";

    /// <summary>Ключ настройки автозапуска в локальном хранилище.</summary>
    public const string AutoStartSettingKey = "background.autostart";

    private readonly ILocalStore _store;
    private readonly IBackgroundRunner _runner;
    private readonly IAutoStartService? _autoStart;

    public BackgroundMode(
        ILocalStore store,
        IBackgroundRunner runner,
        IAutoStartService? autoStart = null)
    {
        _store = store;
        _runner = runner;
        _autoStart = autoStart;
    }

    /// <summary>Фоновый режим включён: приложение остаётся в трее.</summary>
    public bool IsEnabled { get; private set; }

    /// <summary>Автозапуск при входе в систему включён.</summary>
    public bool IsAutoStartEnabled { get; private set; }

    /// <summary>Поддерживается ли фоновый режим на этой платформе.</summary>
    public bool IsSupported => _runner.IsBackgroundSupported;

    /// <summary>Поддерживается ли автозапуск на этой платформе.</summary>
    public bool IsAutoStartSupported => _autoStart?.IsSupported ?? false;

    /// <summary>
    /// Читает сохранённые настройки и поднимает трей, если он был включён.
    /// Выключенный по умолчанию режим после перезагрузки сам не включается.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        IsEnabled = await ReadFlagAsync(TraySettingKey, cancellationToken).ConfigureAwait(true);
        IsAutoStartEnabled = await ReadFlagAsync(AutoStartSettingKey, cancellationToken).ConfigureAwait(true);

        if (IsEnabled)
        {
            await _runner.StartAsync(cancellationToken).ConfigureAwait(true);
        }
    }

    /// <summary>Включает или выключает фоновый режим (ST-01, §4.3).</summary>
    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (enabled && !_runner.IsBackgroundSupported)
        {
            // На платформе без трея фоновый режим включить нельзя (§4.3).
            return;
        }

        IsEnabled = enabled;
        await _store.SetSettingAsync(TraySettingKey, enabled ? "1" : "0", cancellationToken).ConfigureAwait(true);

        if (enabled)
        {
            await _runner.StartAsync(cancellationToken).ConfigureAwait(true);
        }
        else
        {
            await _runner.StopAsync(cancellationToken).ConfigureAwait(true);
        }
    }

    /// <summary>Включает или выключает автозапуск при входе в систему (ST-01).</summary>
    public async Task SetAutoStartAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (enabled && !IsAutoStartSupported)
        {
            return;
        }

        IsAutoStartEnabled = enabled;
        await _store.SetSettingAsync(AutoStartSettingKey, enabled ? "1" : "0", cancellationToken).ConfigureAwait(true);
        _autoStart?.SetEnabled(enabled);
    }

    private async Task<bool> ReadFlagAsync(string key, CancellationToken cancellationToken)
    {
        var value = await _store.GetSettingAsync(key, cancellationToken).ConfigureAwait(true);
        return string.Equals(value, "1", StringComparison.Ordinal);
    }
}
