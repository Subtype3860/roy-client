using Avalonia;
using Avalonia.iOS;
using BackgroundTasks;
using Foundation;
using Roy.App;
using UIKit;

namespace Roy.Ios;

/// <summary>
/// Точка входа iOS-головы: одно приложение, платформенные возможности
/// передаются общей сборке (§10.5).
/// </summary>
[Register("AppDelegate")]
public partial class AppDelegate : AvaloniaAppDelegate<Roy.Ui.App>
{
    public override bool FinishedLaunching(UIApplication application, NSDictionary launchOptions)
    {
        // Точка сборки зависимостей задаётся до создания приложения Avalonia.
        Roy.Ui.App.ViewModelFactory = () => AppComposition.CreateMainWindowViewModel(IosPlatformServices.Create());

        // Фоновая синхронизация: iOS разрешает только opportunistic-задачи,
        // их решение остаётся за системой (§4.3).
        BGTaskScheduler.Shared.Register(IosBackgroundRunner.TaskIdentifier, task => IosBackgroundRunner.Handle(task));

        application.SetMinimumBackgroundFetchInterval(UIApplication.BackgroundFetchIntervalMinimum);

        return base.FinishedLaunching(application, launchOptions);
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        => base.CustomizeAppBuilder(builder).WithInterFont();
}
