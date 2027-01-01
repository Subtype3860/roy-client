using System.Runtime.InteropServices;
using Roy.Platform.Abstractions;
using Microsoft.Win32;

namespace Roy.Platform.Desktop;

/// <summary>
/// Автозапуск приложения при входе в систему (ST-01, §4.3, Q-09).
/// По умолчанию выключен: после перезагрузки приложение не стартует само,
/// пока пользователь не включит режим в настройках.
/// </summary>
public sealed class WindowsAutoStartService : IAutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Roy";

    /// <summary>Автозапуск настраивается в реестре текущего пользователя.</summary>
    public bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>Включён ли автозапуск сейчас.</summary>
    public bool IsEnabled
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                var value = key?.GetValue(ValueName) as string;
                return !string.IsNullOrWhiteSpace(value);
            }
            catch (Exception)
            {
                // Реестр недоступен: автозапуск считается выключенным.
                return false;
            }
        }
    }

    /// <summary>Включает или выключает автозапуск.</summary>
    public void SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (enabled)
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            key?.SetValue(ValueName, path, RegistryValueKind.String);
            return;
        }

        using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        runKey?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
