using System.Runtime.InteropServices;
using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Питание устройства (MD-06): на ПК раздача разрешена при питании от сети.
/// </summary>
public sealed class DesktopPowerConditions : IPowerConditions
{
    public bool IsOnAcPower
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return IsOnAcPowerWindows();
            }

            // На других настольных ОС признак питания от сети недоступен через
            // управляемый API: считаем, что устройство питается от сети.
            return true;
        }
    }

    private static bool IsOnAcPowerWindows()
    {
        try
        {
            if (!GetSystemPowerStatus(out var status))
            {
                return true;
            }

            // 0 — питание от батареи, 1 — от сети, 2 — от резервного источника.
            return status.ACLineStatus != 0;
        }
        catch (DllNotFoundException)
        {
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            return true;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte Reserved;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }
}
