using Roy.Platform.Abstractions;
using UIKit;

namespace Roy.Ios;

/// <summary>
/// Питание устройства iOS (MD-06): раздача разрешена, пока устройство
/// заряжается или заряжено полностью.
/// </summary>
public sealed class IosPowerConditions : IPowerConditions
{
    public bool IsOnAcPower
    {
        get
        {
            try
            {
                var device = UIDevice.CurrentDevice;
                device.BatteryMonitoringEnabled = true;

                return device.BatteryState is UIDeviceBatteryState.Charging or UIDeviceBatteryState.Full;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
