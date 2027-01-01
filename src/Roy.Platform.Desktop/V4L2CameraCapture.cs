using System.Runtime.InteropServices;
using Roy.Core.Camera;
using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Захват камеры на Linux: Video4Linux2 (§4.2, §4.3).
///
/// Модуль открывает /dev/videoN, выбирает формат кадра (YUYV или NV12),
/// различает буферы и отдаёт кадр в BGRA — том же виде, что и другие платформы.
/// Драйверы захвата экрана камерой не считаются (§5.10).
///
/// Код собирается на любой ОС: объявления и структуры проверяются компилятором,
/// а обращения к системе выполняются только на Linux.
/// </summary>
public sealed class V4L2CameraCapture : ICameraCapture, IDisposable
{
    private readonly object _gate = new();
    private readonly List<V4L2Camera> _devices = [];

    private V4L2Camera? _camera;
    private bool _rotated;
    private bool _disposed;

    public V4L2CameraCapture()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        foreach (var device in V4L2Camera.ListDevices())
        {
            _devices.Add(device);
        }
    }

    /// <summary>Камеры, видимые приложению: имя устройства.</summary>
    public static IReadOnlyList<string> ListDevices()
    {
        if (!OperatingSystem.IsLinux())
        {
            return [];
        }

        return V4L2Camera.ListDevices()
            .Select(x => x.Name)
            .Where(x => !CameraPolicy.IsScreenCaptureDevice(x))
            .ToArray();
    }

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return _devices.Count > 0;
            }
        }
    }

    /// <summary>Перечисление устройств выполняется сразу: в Linux оно быстрое.</summary>
    public bool IsReady => true;

    public IReadOnlyList<string> Devices
    {
        get
        {
            lock (_gate)
            {
                return _devices.Select(x => x.Name).ToArray();
            }
        }
    }

    public string DeviceName
    {
        get
        {
            lock (_gate)
            {
                return _devices.Count > 0 ? _devices[0].Name : string.Empty;
            }
        }
    }

    /// <summary>Код последней системной ошибки: errno после неудачного вызова (Linux).</summary>
    public int LastStartError { get; private set; }

    /// <summary>Код ошибки открытия камеры строкой «errno 13» либо пустая строка.</summary>
    public string LastStartErrorText =>
        LastStartError == 0 ? string.Empty : "errno " + LastStartError;

    public bool Start(int deviceIndex = 0)
    {
        if (_disposed || deviceIndex < 0 || !OperatingSystem.IsLinux())
        {
            return false;
        }

        lock (_gate)
        {
            if (_camera is not null)
            {
                return true;
            }

            if (deviceIndex >= _devices.Count)
            {
                return false;
            }

            var device = _devices[deviceIndex];
            var camera = new V4L2Camera(device.Path, device.Name);

            if (!camera.Start(CameraPolicy.CallFrameWidth, CameraPolicy.CallFrameHeight))
            {
                LastStartError = camera.LastError;
                camera.Dispose();
                return false;
            }

            _camera = camera;
            return true;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _camera?.Dispose();
            _camera = null;
        }
    }

    public bool TryCapture(out byte[] pixels, out int width, out int height)
    {
        lock (_gate)
        {
            if (_camera is null)
            {
                pixels = [];
                width = 0;
                height = 0;
                return false;
            }

            if (!_camera.TryCapture(out pixels, out width, out height))
            {
                return false;
            }
        }

        if (_rotated)
        {
            pixels = CameraPolicy.RotateBgra(pixels, width, height);
            (width, height) = (height, width);
        }

        return true;
    }

    public void Rotate()
    {
        lock (_gate)
        {
            _rotated = !_rotated;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }
}
