using Roy.App;
using Roy.Infrastructure.Calls;
using Roy.Platform.Abstractions;

namespace Roy.Android;

/// <summary>
/// Платформенные возможности Android-головы (§4.3, §10.5). Трея и автозапуска
/// на Android нет: приложение работает, пока открыт экран, а фоновый режим
/// включается пользователем явно. Модули камеры делаются последним этапом,
/// поэтому звонок идёт с честно названным тестовым сигналом.
/// </summary>
public static class AndroidPlatformServices
{
    public static PlatformServices Create()
    {
        var context = Android.App.Application.Context;
        var paths = new AndroidAppPaths();

        return new PlatformServices(
            paths,
            AndroidSecretStore.Create(paths.DataDirectory),
            new AndroidSystemNotifier(context),
            new UnsupportedTrayIcon(),
            new UnsupportedAutoStartService(),
            new AndroidBackgroundRunner(context),
            new GenericDeviceStorage(paths.DataDirectory),
            new AndroidNetworkConditions(),
            new AndroidPowerConditions(),
            new FallbackCameraCapture(
                new AndroidCameraCapture(),
                new SyntheticCameraCapture(640, 360, "Тестовый узор (камера не открылась)")),
            new SyntheticMicrophoneCapture(),
            new SilentAudioPlayback(),
            new AndroidPermissions())
        {
            PlatformName = "Android",
        };
    }
}
