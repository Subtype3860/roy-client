using System.Net.NetworkInformation;
using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Состояние сети устройства (MD-06): проводная и Wi‑Fi считаются безлимитными,
/// мобильные подключения — тарифицируемыми. Точный учёт «платных» Wi‑Fi-сетей
/// в .NET недоступен, поэтому режим «только по Wi‑Fi» трактуется консервативно.
/// </summary>
public sealed class DesktopNetworkConditions : INetworkConditions
{
    public bool IsConnected
    {
        get
        {
            try
            {
                return NetworkInterface.GetIsNetworkAvailable();
            }
            catch (NetworkInformationException)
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
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }

                    if (adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                        or NetworkInterfaceType.Wireless80211)
                    {
                        return true;
                    }
                }
            }
            catch (NetworkInformationException)
            {
                return false;
            }

            return false;
        }
    }
}
