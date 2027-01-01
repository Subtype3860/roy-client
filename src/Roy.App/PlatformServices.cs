using Roy.Platform.Abstractions;

namespace Roy.App;

/// <summary>
/// Платформенные возможности головы (§4.2, §4.3, §10.5). Общий код не знает
/// ни о трее, ни о Keychain, ни о Keystore: платформа передаёт готовые
/// реализации интерфейсов, всё остальное у них общее.
/// </summary>
public sealed record PlatformServices(
    IAppPaths Paths,
    ISecretStore Secrets,
    ISystemNotifier Notifier,
    ITrayIcon Tray,
    IAutoStartService AutoStart,
    IBackgroundRunner BackgroundRunner,
    IDeviceStorage Storage,
    INetworkConditions Network,
    IPowerConditions Power,
    ICameraCapture Camera,
    IMicrophoneCapture Microphone,
    IAudioPlayback Speaker,
    IPermissionService? Permissions = null)
{
    /// <summary>
    /// Сообщение для пользователя о выбранном каталоге данных, если основной
    /// каталог ОС недоступен для записи и приложение ушло в запасной.
    /// </summary>
    public string? DataRootNotice { get; init; }

    /// <summary>Имя платформы: попадает в диагностику и в след звонка.</summary>
    public string PlatformName { get; init; } = "Неизвестная платформа";
}
