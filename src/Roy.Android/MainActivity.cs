using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia;
using Avalonia.Android;
using Roy.App;

namespace Roy.Android;

/// <summary>
/// Точка входа Android-головы: одно окно приложения, платформенные возможности
/// передаются общей сборке (§10.5).
/// </summary>
[Activity(
    Label = "Рой",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout | ConfigChanges.UiMode | ConfigChanges.Density)]
public sealed class MainActivity : AvaloniaMainActivity<Roy.Ui.App>
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        // Точка сборки зависимостей задаётся до создания приложения Avalonia.
        Roy.Ui.App.ViewModelFactory = () => AppComposition.CreateMainWindowViewModel(AndroidPlatformServices.Create());
        base.OnCreate(savedInstanceState);
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        => base.CustomizeAppBuilder(builder).WithInterFont();
}
