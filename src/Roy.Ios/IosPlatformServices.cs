using Roy.App;
using Roy.Infrastructure.Calls;
using Roy.Platform.Abstractions;

namespace Roy.Ios;

/// <summary>
/// Платформенные возможности iOS-головы (§4.3, §10.5). Трея и автозапуска на
/// iOS нет: приложение живёт, пока открыт экран, а фоновая синхронизация
/// opportunistic и решается системой. Модули камеры делаются последним этапом,
/// поэтому звонок идёт с честно названным тестовым сигналом.
/// </summary>
public static class IosPlatformServices
{
    public static PlatformServices Create()
    {
        var paths = new IosAppPaths();

        return new PlatformServices(
            paths,
            new IosSecretStore(),
            new IosSystemNotifier(),
            new UnsupportedTrayIcon(),
            new UnsupportedAutoStartService(),
            new IosBackgroundRunner(),
            new GenericDeviceStorage(paths.DataDirectory),
            new GenericNetworkConditions(),
            new IosPowerConditions(),
            new FallbackCameraCapture(
                new IosCameraCapture(),
                new SyntheticCameraCapture(640, 360, "Тестовый узор (камера не открылась)")),
            new SyntheticMicrophoneCapture(),
            new SilentAudioPlayback(),
            new IosPermissions())
        {
            PlatformName = "iOS",
        };
    }
}
