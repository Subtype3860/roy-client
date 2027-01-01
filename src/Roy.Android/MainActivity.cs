using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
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
    /// <summary>Текущая activity: нужна для запроса разрешений (§4.3).</summary>
    internal static MainActivity? Current { get; private set; }

    /// <summary>Ожидание результата запроса разрешения на камеру.</summary>
    internal static TaskCompletionSource<bool>? PendingPermission { get; set; }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;

        // Точка сборки зависимостей задаётся до создания приложения Avalonia.
        Roy.Ui.App.ViewModelFactory = () => AppComposition.CreateMainWindowViewModel(AndroidPlatformServices.Create());
        base.OnCreate(savedInstanceState);
    }

    /// <summary>
    /// Ответ системы на запрос разрешения: результат отдаётся ожидающему
    /// вызову камеры (§4.3, CA-08).
    /// </summary>
    public override void OnRequestPermissionsResult(
        int requestCode,
        string[] permissions,
        [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);

        var pending = PendingPermission;
        PendingPermission = null;
        pending?.TrySetResult(grantResults.Length > 0 && grantResults[0] == Permission.Granted);
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        => base.CustomizeAppBuilder(builder).WithInterFont();
}
