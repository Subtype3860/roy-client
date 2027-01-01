using System.Runtime.InteropServices;
using Roy.Core.Camera;

namespace Roy.Platform.Desktop;

/// <summary>
/// Устройство захвата Video4Linux2: открытие, выбор формата и чтение кадра.
/// Код одинаково собирается на любой ОС, обращения к системе идут только на Linux.
/// </summary>
internal sealed class V4L2Camera : IDisposable
{
    private const int BufferCount = 4;

    private readonly IntPtr[] _buffers = new IntPtr[BufferCount];
    private readonly int[] _lengths = new int[BufferCount];

    private int _fd = -1;
    private int _width;
    private int _height;
    private int _format;

    public V4L2Camera(string path, string name)
    {
        Path = path;
        Name = name;
    }

    /// <summary>Путь устройства: /dev/video0.</summary>
    public string Path { get; }

    /// <summary>Имя камеры из sysfs.</summary>
    public string Name { get; }

    /// <summary>Код последней системной ошибки (errno).</summary>
    public int LastError { get; private set; }

    /// <summary>Камеры системы: устройства, способные отдавать видеопоток.</summary>
    public static IReadOnlyList<V4L2Camera> ListDevices()
    {
        var result = new List<V4L2Camera>();

        if (!OperatingSystem.IsLinux())
        {
            return result;
        }

        string[] paths;
        try
        {
            paths = Directory.GetFiles("/dev", "video*");
        }
        catch (Exception)
        {
            return result;
        }

        Array.Sort(paths, StringComparer.Ordinal);

        foreach (var path in paths)
        {
            var camera = new V4L2Camera(path, ReadName(path));
            if (camera.Probe())
            {
                result.Add(camera);
            }
            else
            {
                camera.Dispose();
            }
        }

        return result;
    }

    /// <summary>Имя устройства из sysfs: /sys/class/video4linux/video0/name.</summary>
    private static string ReadName(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        var sysfs = "/sys/class/video4linux/" + name + "/name";

        try
        {
            if (File.Exists(sysfs))
            {
                var text = File.ReadAllText(sysfs).Trim();
                if (text.Length > 0)
                {
                    return text;
                }
            }
        }
        catch (Exception)
        {
            // Имя недоступно — показываем путь устройства.
        }

        return name;
    }

    /// <summary>Проверка возможностей: устройство умеет отдавать видеопоток.</summary>
    private bool Probe()
    {
        var fd = Open();
        if (fd < 0)
        {
            return false;
        }

        try
        {
            var capability = new V4L2.V4L2Capability();
            if (V4L2.Ioctl(fd, V4L2.QueryCapability, ref capability) != 0)
            {
                return false;
            }

            return (capability.Capabilities & V4L2.CapVideoCapture) != 0
                && (capability.Capabilities & V4L2.CapStreaming) != 0;
        }
        finally
        {
            V4L2.Close(fd);
        }
    }

    /// <summary>Открытие устройства захвата.</summary>
    private int Open()
    {
        var fd = V4L2.Open(Path, V4L2.OpenReadWrite);
        if (fd < 0)
        {
            LastError = Marshal.GetLastWin32Error();
        }

        return fd;
    }

    /// <summary>
    /// Запуск потока: выбирается формат кадра, выделяются буферы,
    /// поток включается. Размер кадра — от камеры, если она не поддерживает
    /// запрошенный: звонку важнее получить кадр, чем получить ровный кадр.
    /// </summary>
    public bool Start(int width, int height)
    {
        if (_fd >= 0)
        {
            return true;
        }

        var fd = Open();
        if (fd < 0)
        {
            return false;
        }

        _fd = fd;

        var capability = new V4L2.V4L2Capability();
        if (V4L2.Ioctl(fd, V4L2.QueryCapability, ref capability) != 0)
        {
            LastError = Marshal.GetLastWin32Error();
            Dispose();
            return false;
        }

        if (!TrySetFormat(fd, width, height) || !StartStreaming(fd))
        {
            Dispose();
            return false;
        }

        return true;
    }

    /// <summary>Выбор формата кадра: YUYV, затем NV12.</summary>
    private bool TrySetFormat(int fd, int width, int height)
    {
        foreach (var candidate in new[] { V4L2.FourccYuyv, V4L2.FourccNv12 })
        {
            var format = new V4L2.V4L2Format
            {
                Type = V4L2.FmtTypeVideoCapture,
                PixelFormat = (uint)candidate,
                Width = (uint)width,
                Height = (uint)height,
            };

            if (V4L2.Ioctl(fd, V4L2.SetFormat, ref format) != 0)
            {
                continue;
            }

            // Драйвер мог подменить формат: тогда берём следующий вариант.
            if (format.PixelFormat != (uint)candidate)
            {
                continue;
            }

            _format = (int)format.PixelFormat;
            _width = (int)format.Width;
            _height = (int)format.Height;
            return true;
        }

        LastError = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>Выделение буферов и запуск потока.</summary>
    private bool StartStreaming(int fd)
    {
        var request = new V4L2.V4L2RequestBuffers
        {
            Count = BufferCount,
            Type = V4L2.BufTypeVideoCapture,
            Memory = V4L2.MemoryMmap,
        };

        if (V4L2.Ioctl(fd, V4L2.RequestBuffers, ref request) != 0 || request.Count == 0)
        {
            LastError = Marshal.GetLastWin32Error();
            return false;
        }

        for (var index = 0; index < request.Count && index < BufferCount; index++)
        {
            var buffer = new V4L2.V4L2Buffer { Index = (uint)index, Type = V4L2.BufTypeVideoCapture };
            if (V4L2.Ioctl(fd, V4L2.QueryBuffer, ref buffer) != 0)
            {
                LastError = Marshal.GetLastWin32Error();
                return false;
            }

            var address = V4L2.Mmap(IntPtr.Zero, (uint)buffer.Length, V4L2.ProtReadWrite, V4L2.MapShared, fd, buffer.Offset);
            if (address == IntPtr.Zero || address.ToInt64() == -1)
            {
                LastError = Marshal.GetLastWin32Error();
                return false;
            }

            _buffers[index] = address;
            _lengths[index] = (int)buffer.Length;

            var queue = buffer;
            if (V4L2.Ioctl(fd, V4L2.QueueBuffer, ref queue) != 0)
            {
                LastError = Marshal.GetLastWin32Error();
                return false;
            }
        }

        var type = V4L2.BufTypeVideoCapture;
        if (V4L2.Ioctl(fd, V4L2.StreamOn, ref type) != 0)
        {
            LastError = Marshal.GetLastWin32Error();
            return false;
        }

        return true;
    }

    /// <summary>Чтение кадра: кадр переводится в BGRA.</summary>
    public bool TryCapture(out byte[] pixels, out int width, out int height)
    {
        pixels = [];
        width = 0;
        height = 0;

        if (_fd < 0)
        {
            return false;
        }

        var buffer = new V4L2.V4L2Buffer { Type = V4L2.BufTypeVideoCapture };
        if (V4L2.Ioctl(_fd, V4L2.DequeueBuffer, ref buffer) != 0)
        {
            LastError = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            var index = (int)buffer.Index;
            if (index < 0 || index >= BufferCount)
            {
                return false;
            }

            var length = (int)Math.Min(buffer.BytesUsed, (uint)_lengths[index]);
            if (length <= 0)
            {
                return false;
            }

            var raw = new byte[length];
            Marshal.Copy(_buffers[index], raw, 0, length);

            pixels = _format == V4L2.FourccNv12
                ? PixelConversion.Nv12ToBgra(raw, _width, _height)
                : PixelConversion.YuyvToBgra(raw, _width, _height);

            width = _width;
            height = _height;
            return pixels.Length > 0;
        }
        finally
        {
            // Буфер возвращается в очередь: иначе поток остановится.
            var queue = buffer;
            V4L2.Ioctl(_fd, V4L2.QueueBuffer, ref queue);
        }
    }

    public void Dispose()
    {
        if (_fd >= 0)
        {
            var type = V4L2.BufTypeVideoCapture;
            V4L2.Ioctl(_fd, V4L2.StreamOff, ref type);
            V4L2.Close(_fd);
            _fd = -1;
        }

        for (var index = 0; index < BufferCount; index++)
        {
            if (_buffers[index] == IntPtr.Zero)
            {
                continue;
            }

            V4L2.Munmap(_buffers[index], (uint)_lengths[index]);
            _buffers[index] = IntPtr.Zero;
        }
    }
}
