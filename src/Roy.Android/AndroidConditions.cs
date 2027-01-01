using Android.Content;
using Android.Net;
using Android.OS;
using Roy.Platform.Abstractions;

namespace Roy.Android;

/// <summary>
/// Состояние сети Android (MD-06): Wi‑Fi безлимитен, мобильная сеть тарифицируется.
/// </summary>
public sealed class AndroidNetworkConditions : INetworkConditions
{
    public bool IsConnected
    {
        get
        {
            try
            {
                var manager = (ConnectivityManager?)Android.App.Application.Context
                    .GetSystemService(Context.ConnectivityService);
                var network = manager?.ActiveNetwork;
                if (manager is null || network is null)
                {
                    return false;
                }

                return manager.GetNetworkCapabilities(network)?.HasCapability(NetCapability.Internet) == true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public bool IsUnmetered
    {
        get
        {
            try
            {
                var manager = (ConnectivityManager?)Android.App.Application.Context
                    .GetSystemService(Context.ConnectivityService);
                var network = manager?.ActiveNetwork;
                if (manager is null || network is null)
                {
                    return false;
                }

                return manager.GetNetworkCapabilities(network)?.HasTransport(TransportType.Wifi) == true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}

/// <summary>
/// Питание устройства Android (MD-06): раздача разрешена, пока устройство
/// заряжается или заряжено полностью.
/// </summary>
public sealed class AndroidPowerConditions : IPowerConditions
{
    public bool IsOnAcPower
    {
        get
        {
            try
            {
                var manager = (Android.OS.BatteryManager?)Android.App.Application.Context
                    .GetSystemService(Context.BatteryService);
                var status = manager?.BatteryStatus;

                return status is BatteryStatus.Plugged or BatteryStatus.Full;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
