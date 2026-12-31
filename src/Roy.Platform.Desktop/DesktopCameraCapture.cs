using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Захват камеры на Windows: Media Foundation (§4.2, §4.3).
/// Современные камеры (UVC) не видны через Video for Windows — их открывает
/// Media Foundation. Драйверы захвата экрана камерой не считаются (§5.10).
/// На других ОС модуль захвата подключается отдельно.
///
/// Перечисление устройств идёт в фоне: поиск камеры занимает секунды, и синхронное
/// перечисление задерживало запуск приложения. Список камер заполняется, когда
/// перечисление завершилось, а включение камеры дожидается результата — иначе звонок
/// ушёл бы с запасным узором из-за нетерпения.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DesktopCameraCapture : ICameraCapture, IDisposable
{
    /// <summary>Сколько включение камеры ждёт результата фонового перечисления.</summary>
    private static readonly TimeSpan EnumerationTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Перечисление устройств: один раз на процесс, результат общий для всех
    /// экземпляров. Работает в отдельном потоке: вызов перечисления занимает секунды.
    /// </summary>
    private static readonly Lazy<Task<IReadOnlyList<CameraDevice>>> Enumeration = new(
        () => Task.Factory.StartNew(
            () => MediaFoundationCamera.ListDevices(),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Признаки драйверов захвата экрана. §5.10 требует, чтобы в продукте
    /// демонстрация экрана отсутствовала, поэтому такой источник камерой не считается.</summary>
    private static readonly string[] ScreenCaptureMarkers =
    [
        "Microsoft WDM Image Capture",
        "Screen Capture",
        "Windows Screen Capture",
        "Захват экрана",
    ];

    private readonly object _gate = new();
    private readonly List<CameraDevice> _devices = [];
    private readonly Task _refresh;

    private MediaFoundationCamera? _camera;
    private bool _rotated;
    private bool _disposed;

    public DesktopCameraCapture()
    {
        if (!OperatingSystem.IsWindows())
        {
            _refresh = Task.CompletedTask;
            return;
        }

        // Перечисление идёт в фоне: конструктор возвращается сразу.
        _refresh = RefreshAsync();
    }

    /// <summary>
    /// Перечисление устройств выполняется один раз на процесс: результат кладётся
    /// в общий кэш, а каждый модуль забирает свою копию списка.
    /// </summary>
    private async Task RefreshAsync()
    {
        try
        {
            var devices = await Enumeration.Value.ConfigureAwait(false);

            lock (_gate)
            {
                _devices.Clear();
                _devices.AddRange(devices);
            }
        }
        catch (Exception)
        {
            // Перечисление не удалось: устройств нет, сработает запасной источник.
        }
    }

    /// <summary>Камеры, видимые приложению: имя устройства.</summary>
    public static IReadOnlyList<string> ListDevices()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            // То же фоновое перечисление, что и у работающего модуля.
            var devices = Enumeration.Value.GetAwaiter().GetResult();
            return devices.Select(x => x.Name).ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>Драйвер захвата экрана — это не камера (§5.10).</summary>
    public static bool IsScreenCapture(string deviceName)
    {
        foreach (var marker in ScreenCaptureMarkers)
        {
            if (deviceName.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

    /// <summary>
    /// Перечисление завершено: пока модуль не готов, список камер ещё пуст —
    /// устройство ищется в фоне.
    /// </summary>
    public bool IsReady => _refresh.IsCompleted;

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

    /// <summary>Имя выбранной камеры: пустое, если камеры на машине нет.</summary>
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

    /// <summary>
    /// Код последней системной ошибки при открытии камеры: HRESULT, который вернула
    /// Windows (0x80070005 — доступ запрещён, 0x800705B4 — устройство не нашлось
    /// вовремя). Ноль — ошибок не было.
    /// </summary>
    public int LastStartError { get; private set; }

    /// <summary>Код ошибки открытия камеры строкой «0x80070005» либо пустая строка.</summary>
    public string LastStartErrorText =>
        LastStartError == 0 ? string.Empty : "0x" + ((uint)LastStartError).ToString("X8");

    public bool Start(int deviceIndex = 0)
    {
        if (_disposed || deviceIndex < 0)
        {
            return false;
        }

        // Перечисление идёт в фоне: включаем камеру только когда устройство найдено.
        if (!WaitForEnumeration(EnumerationTimeout))
        {
            LastStartError = unchecked((int)0x800705B4);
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

            var camera = new MediaFoundationCamera(_devices[deviceIndex].Activate);

            if (!camera.Start())
            {
                LastStartError = camera.LastError;
                camera.Dispose();
                return false;
            }

            _camera = camera;
            return true;
        }
    }

    /// <summary>Ждёт завершения фонового перечисления устройств.</summary>
    private bool WaitForEnumeration(TimeSpan timeout)
    {
        try
        {
            return _refresh.Wait(timeout);
        }
        catch (Exception)
        {
            return false;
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
            // Повёрнутый кадр имеет другие стороны: 640×480 → 480×640.
            pixels = RotateBgra(pixels, width, height);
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

        // Устройства перечисления принадлежат общему кэшу процесса: освобождать их
        // здесь нельзя, иначе другие экземпляры модуля останутся без камеры.
    }

    /// <summary>Поворот изображения на 90 градусов по часовой стрелке.</summary>
    internal static byte[] RotateBgra(byte[] source, int width, int height)
    {
        var result = new byte[source.Length];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var from = ((y * width) + x) * 4;
                var to = ((x * (height - 1 - y)) + y) * 4;
                result[to] = source[from];
                result[to + 1] = source[from + 1];
                result[to + 2] = source[from + 2];
                result[to + 3] = source[from + 3];
            }
        }

        return result;
    }
}
