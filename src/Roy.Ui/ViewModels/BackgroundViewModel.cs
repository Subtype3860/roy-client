using CommunityToolkit.Mvvm.ComponentModel;
using Roy.Application.UseCases;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Экран «Фон» (§9.4, ST-01, CA-06, §4.3, Q-09): трей, автозапуск и честное
/// описание того, что возможно на этой платформе. По умолчанию всё выключено:
/// после перезагрузки приложение само не запускается, а закрытие окна
/// завершает его, пока пользователь не включил фоновый режим.
/// </summary>
public sealed partial class BackgroundViewModel : ViewModelBase
{
    private readonly BackgroundMode _mode;
    private readonly MediaPolicyEngine? _policy;
    private bool _applying;

    public BackgroundViewModel(BackgroundMode mode, MediaPolicyEngine? policy = null)
    {
        _mode = mode;
        _policy = policy;
    }

    /// <summary>
    /// Состояние передач по условиям сети и питания (MD-06, ST-03): приложение
    /// показывает, раздаёт оно сейчас или ждёт сеть и зарядку.
    /// </summary>
    [ObservableProperty]
    private string _transferNotice = string.Empty;

    /// <summary>Фоновый режим включён: приложение остаётся в трее.</summary>
    [ObservableProperty]
    private bool _trayEnabled;

    /// <summary>Автозапуск при входе в систему включён.</summary>
    [ObservableProperty]
    private bool _autoStartEnabled;

    /// <summary>Трей поддерживается на этой платформе.</summary>
    public bool IsTraySupported => _mode.IsSupported;

    /// <summary>Автозапуск поддерживается на этой платформе.</summary>
    public bool IsAutoStartSupported => _mode.IsAutoStartSupported;

    /// <summary>Что происходит при закрытии окна (CA-06, §4.3).</summary>
    public string CloseBehaviourText => IsTraySupported
        ? "Окно закрывается, приложение остаётся в трее и принимает звонки в фоне."
        : "Закрытие окна завершает приложение: трей на этой платформе не поддерживается.";

    /// <summary>Ограничения фонового режима: их нельзя обещать (§4.3, Q-09).</summary>
    public string LimitsText =>
        "На ПК приложение остаётся в трее и принимает звонки в фоне, пока вы его не выключили. "
        + "На Android для этого нужен включённый режим «Принимать звонки в фоне», на iOS — только "
        + "активное приложение: там фоновые звонки невозможны. Push-уведомлений нет: если "
        + "приложение выключено, звонок не придёт, а после синхронизации появится запись "
        + "о пропущенном звонке.";

    /// <summary>Состояние режима: одной строкой.</summary>
    [ObservableProperty]
    private string _statusText = "Фон";

    /// <summary>Причина отказа: например, трей не поддерживается.</summary>
    [ObservableProperty]
    private string _errorText = string.Empty;

    /// <summary>
    /// Читает сохранённые настройки при старте: трей поднимается, только если
    /// пользователь включил его сам (CA-06, Q-09).
    /// </summary>
    public async Task InitializeAsync()
    {
        await _mode.InitializeAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Обновляет состояние переключателей.</summary>
    public async Task RefreshAsync()
    {
        _applying = true;
        try
        {
            TrayEnabled = _mode.IsEnabled;
            AutoStartEnabled = _mode.IsAutoStartEnabled;
        }
        finally
        {
            _applying = false;
        }

        StatusText = _mode.IsEnabled
            ? "Фоновый режим включён: приложение работает в трее."
            : "Фоновый режим выключен: закрытие окна завершает приложение.";

        var blockReason = _policy is null
            ? null
            : await _policy.GetTransferBlockReasonAsync().ConfigureAwait(true);

        TransferNotice = blockReason
            ?? "Передачи разрешены: сеть безлимитная, питание от сети. Файлы раздаются пирам.";
    }

    /// <summary>
    /// Переключатель фонового режима. Применение идёт по изменению свойства:
    /// так не зависит от того, когда именно срабатывает команда переключателя.
    /// </summary>
    partial void OnTrayEnabledChanged(bool value)
    {
        if (_applying)
        {
            return;
        }

        _ = ApplyTrayAsync(value);
    }

    /// <summary>Переключатель автозапуска.</summary>
    partial void OnAutoStartEnabledChanged(bool value)
    {
        if (_applying)
        {
            return;
        }

        _ = ApplyAutoStartAsync(value);
    }

    private async Task ApplyTrayAsync(bool enabled)
    {
        try
        {
            await _mode.SetEnabledAsync(enabled).ConfigureAwait(true);
            ErrorText = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось переключить фоновый режим: " + ex.Message;
        }

        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task ApplyAutoStartAsync(bool enabled)
    {
        try
        {
            await _mode.SetAutoStartAsync(enabled).ConfigureAwait(true);
            ErrorText = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось переключить автозапуск: " + ex.Message;
        }

        await RefreshAsync().ConfigureAwait(true);
    }
}
