using Roy.Platform.Abstractions;

namespace Roy.App;

/// <summary>
/// Ёмкость носителя, где лежат данные приложения (§5.6, MD-04). Считается через
/// <see cref="DriveInfo"/>: этот путь работает на всех целевых ОС, а точный
/// ответ даёт платформа — подключается, когда он нужен.
/// </summary>
public sealed class GenericDeviceStorage : IDeviceStorage
{
    private readonly DriveInfo _drive;

    public GenericDeviceStorage(string dataDirectory)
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
