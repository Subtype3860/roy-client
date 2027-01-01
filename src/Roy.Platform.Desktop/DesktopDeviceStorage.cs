using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Ёмкость и свободное место на носителе, где лежат данные приложения (§5.6, MD-04).
/// </summary>
public sealed class DesktopDeviceStorage : IDeviceStorage
{
    private readonly DriveInfo _drive;

    public DesktopDeviceStorage(string dataDirectory)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(dataDirectory));
        _drive = new DriveInfo(string.IsNullOrEmpty(root) ? Path.GetPathRoot(Environment.CurrentDirectory)! : root);
    }

    public long TotalBytes
    {
        get
        {
            try
            {
                return _drive.TotalSize;
            }
            catch (Exception)
            {
                // Носитель может быть недоступен: тогда ёмкость неизвестна, политика это учтёт.
                return 0;
            }
        }
    }

    public long FreeBytes
    {
        get
        {
            try
            {
                return _drive.AvailableFreeSpace;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }
}
