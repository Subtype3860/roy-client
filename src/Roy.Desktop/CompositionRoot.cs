using Roy.App;
using Roy.Infrastructure.Calls;
using Roy.Platform.Abstractions;
using Roy.Platform.Desktop;
using Roy.Ui.ViewModels;

namespace Roy.Desktop;

/// <summary>
/// Сборка графа зависимостей для настольной головы. Общая часть вынесена
/// в <see cref="AppComposition"/>: здесь только платформенные реализации (§10.5).
/// </summary>
internal static class CompositionRoot
{
    public static MainWindowViewModel CreateMainWindowViewModel()
    {
        var paths = new DesktopAppPaths();

        // Каталог данных ОС бывает закрыт для записи (защита папок, антивирус, read-only
        // профиль). Тогда клиент работает с запасным каталогом и говорит об этом в интерфейсе.
        string? notice = null;
        if (paths.UsedFallback)
        {
            notice = $"данные в запасном каталоге: {paths.RootDirectory}";
        }

        // Трей и системные уведомления (CA-06, ST-02, §4.3): на Windows значок
        // в трее и всплывающие сообщения, на других платформах — честная заглушка.
        ITrayIcon tray;
        ISystemNotifier notifier;

        if (OperatingSystem.IsWindows())
        {
            var windowsTray = new WindowsTrayService();
            tray = windowsTray;
            notifier = windowsTray;
        }
        else
        {
            var emptyTray = new NullTrayService();
            tray = emptyTray;
            notifier = emptyTray;
        }

        var services = new PlatformServices(
            paths,
            DesktopSecretStore.Create(paths.DataDirectory),
            notifier,
            tray,
            new WindowsAutoStartService(),
            new DesktopBackgroundRunner(tray),
            new DesktopDeviceStorage(paths.DataDirectory),
            new DesktopNetworkConditions(),
            new DesktopPowerConditions(),
            CreateCamera(),
            CreateMicrophone(),
            CreateSpeaker(),
            new DesktopPermissions())
        {
            DataRootNotice = notice,
            PlatformName = "Настольная ОС",
        };

        return AppComposition.CreateMainWindowViewModel(services);
    }

    /// <summary>
    /// Камера: устройство текущей ОС, иначе — тестовый узор.
    /// Найденное устройство дополнительно страхуется откатом на тестовый узор:
    /// если система не даёт камеру открыть, об этом прямо сообщается в следе
    /// и в интерфейсе, а не выдаётся узор за живую картинку (CA-08).
    /// </summary>
    private static ICameraCapture CreateCamera()
    {
        var fallback = new SyntheticCameraCapture(640, 360, "Тестовый узор (камера не открылась)");

        if (OperatingSystem.IsWindows())
        {
            // Перечисление камер идёт в фоне, поэтому решение о запасном источнике
            // принимается при включении камеры, а не при запуске приложения.
            return new FallbackCameraCapture(new DesktopCameraCapture(), fallback);
        }

        if (OperatingSystem.IsLinux())
        {
            // Linux: Video4Linux2 — устройства /dev/videoN (§4.2).
            return new FallbackCameraCapture(new V4L2CameraCapture(), fallback);
        }

#if OSX
        if (OperatingSystem.IsMacOS())
        {
            // macOS: AVFoundation — встроенная камера (§4.2).
            return new FallbackCameraCapture(new Roy.Platform.Macos.MacOsCameraCapture(), fallback);
        }
#endif

        return fallback;
    }

    /// <summary>Микрофон: устройство Windows, иначе — тестовый сигнал.</summary>
    private static IMicrophoneCapture CreateMicrophone()
    {
        if (OperatingSystem.IsWindows() && DesktopMicrophoneCapture.ProbeDevice())
        {
            return new DesktopMicrophoneCapture();
        }

        return new SyntheticMicrophoneCapture();
    }

    /// <summary>Вывод звука: устройство Windows, иначе — вывод без звука.</summary>
    private static IAudioPlayback CreateSpeaker()
    {
        if (OperatingSystem.IsWindows() && DesktopAudioPlayback.ProbeDevice())
        {
            return new DesktopAudioPlayback();
        }

        return new SilentAudioPlayback();
    }
}
