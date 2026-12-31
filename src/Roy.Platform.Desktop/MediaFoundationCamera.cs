using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>Источник камеры, найденный через Media Foundation.</summary>
[SupportedOSPlatform("windows")]
internal sealed class CameraDevice
{
    public CameraDevice(string name, IMFActivate activate)
    {
        Name = name;
        Activate = activate;
    }

    /// <summary>Имя устройства.</summary>
    public string Name { get; }

    /// <summary>Активируемый источник: из него открывается читатель.</summary>
    public IMFActivate Activate { get; }
}

/// <summary>
/// Захват камеры на Windows через Media Foundation (§4.2: для Windows рекомендован
/// именно Media Foundation). Источник читается в фоновом потоке, в интерфейс
/// отдаётся последний кадр в формате BGRA.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class MediaFoundationCamera : IDisposable
{
    /// <summary>Предпочтительные размеры кадра: ширина, высота.</summary>
    private static readonly (int Width, int Height)[] PreferredSizes =
    [
        (640, 480),
        (1280, 720),
        (640, 360),
    ];

    /// <summary>Коэффициенты приведения YUV (BT.601, ограниченный диапазон) в BGRA.</summary>
    private static readonly int[] LumaTable = BuildLumaTable();

    private static readonly int[] ChromaGreen = BuildChromaTable(-100);

    private static readonly int[] ChromaBlue = BuildChromaTable(516);

    private static readonly int[] ChromaRed = BuildChromaTable(409);

    private static readonly int[] ChromaGreenV = BuildChromaTable(-208);

    private readonly object _gate = new();
    private readonly IMFActivate _activate;

    private IMFSourceReader? _reader;
    private IMFMediaSource? _source;
    private Thread? _thread;
    private byte[]? _frame;
    private int _width;
    private int _height;
    private int _stride;
    private FrameFormat _format = FrameFormat.None;
    private volatile bool _running;
    private bool _disposed;

    private static int _started;

    /// <summary>Формат кадра, который отдаёт источник.</summary>
    private enum FrameFormat
    {
        None,
        Rgb32,
        Nv12,
    }

    public MediaFoundationCamera(IMFActivate activate)
    {
        _activate = activate;
    }

    /// <summary>Запускает Media Foundation один раз на процесс.</summary>
    public static bool EnsureStarted()
    {
        EnsureComInitialized();

        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            if (MediaFoundation.MFStartup(MediaFoundation.Version, 0) != 0)
            {
                Interlocked.Exchange(ref _started, 0);
                return false;
            }
        }

        return true;
    }

    /// <summary>Инициализирует COM в текущем потоке (многопоточный apartment).</summary>
    public static void EnsureComInitialized()
    {
        var hr = MediaFoundation.CoInitializeEx(IntPtr.Zero, MediaFoundation.CoInitMultithreaded);

        // COM уже инициализирован (S_FALSE) или в другом apartment — это не ошибка.
        if (hr != 0 && hr != MediaFoundation.RpcChangedMode && hr != 1)
        {
            // Инициализация не удалась: вызывающий код всё равно получит HRESULT.
        }
    }

    /// <summary>
    /// Устройства захвата видео: перечисляются источники Media Foundation,
    /// у которых есть видеопоток. Драйверы захвата экрана камерой не считаются (§5.10).
    /// </summary>
    public static IReadOnlyList<CameraDevice> ListDevices()
    {
        var devices = new List<CameraDevice>();

        if (!EnsureStarted())
        {
            return devices;
        }

        IntPtr array;
        uint count;

        try
        {
            // Перечисляем только источники видеозахвата: Media Foundation требует
            // непустой набор атрибутов (с пустым — MF_E_ATTRIBUTENOTFOUND).
            if (MediaFoundation.MFCreateAttributes(out var attributes, out _) != 0 || attributes is null)
            {
                return devices;
            }

            var sourceType = MediaFoundation.AttributeSourceType;
            var videoCapture = MediaFoundation.SourceTypeVideoCapture;
            attributes.SetGUID(ref sourceType, ref videoCapture);

            if (MediaFoundation.MFEnumDeviceSources(attributes, out array, out count) != 0 ||
                count == 0 ||
                array == IntPtr.Zero)
            {
                return devices;
            }
        }
        catch (Exception)
        {
            return devices;
        }

        try
        {
            for (var i = 0; i < count; i++)
            {
                var pointer = Marshal.ReadIntPtr(array, (int)(i * IntPtr.Size));

                if (pointer == IntPtr.Zero)
                {
                    continue;
                }

                IMFActivate? activate = null;

                try
                {
                    activate = (IMFActivate)Marshal.GetObjectForIUnknown(pointer);

                    var name = ReadFriendlyName(activate);

                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    // Драйвер захвата экрана камерой не считается (§5.10).
                    if (DesktopCameraCapture.IsScreenCapture(name))
                    {
                        continue;
                    }

                    if (!IsVideoCapture(activate))
                    {
                        continue;
                    }

                    devices.Add(new CameraDevice(name, activate));
                    activate = null;
                }
                catch (Exception)
                {
                    // Источник без читаемого имени или видеопотока пропускается.
                }
                finally
                {
                    if (activate is not null)
                    {
                        try
                        {
                            Marshal.ReleaseComObject(activate);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
            }
        }
        finally
        {
            MediaFoundation.CoTaskMemFree(array);
        }

        return devices;
    }

    /// <summary>Имя устройства из атрибута источника.</summary>
    private static string ReadFriendlyName(IMFActivate activate)
    {
        var key = MediaFoundation.AttributeFriendlyName;
        IntPtr text;

        if (activate.GetAllocatedString(ref key, out text, out _) != 0 || text == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            return Marshal.PtrToStringUni(text) ?? string.Empty;
        }
        finally
        {
            MediaFoundation.CoTaskMemFree(text);
        }
    }

    /// <summary>
    /// Является ли источник камерой: тип источника «видеозахват» либо наличие
    /// видеопотока, если тип не объявлен.
    /// </summary>
    private static bool IsVideoCapture(IMFActivate activate)
    {
        var sourceType = ReadSourceType(activate);

        if (sourceType == MediaFoundation.SourceTypeAudioCapture)
        {
            return false;
        }

        if (sourceType == MediaFoundation.SourceTypeVideoCapture)
        {
            return true;
        }

        return HasVideoStream(activate);
    }

    /// <summary>GUID типа источника из атрибута MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE.</summary>
    private static Guid ReadSourceType(IMFActivate activate)
    {
        var key = MediaFoundation.AttributeSourceType;

        try
        {
            return activate.GetGUID(ref key, out var value) == 0 ? value : Guid.Empty;
        }
        catch (Exception)
        {
            return Guid.Empty;
        }
    }

    /// <summary>Есть ли у источника видеопоток: тип носителя проверяется по основному типу.</summary>
    private static bool HasVideoStream(IMFActivate activate)
    {
        IMFMediaSource? source = null;
        IMFSourceReader? reader = null;

        try
        {
            var iid = typeof(IMFMediaSource).GUID;
            IntPtr raw;

            if (activate.ActivateObject(ref iid, out raw) != 0 || raw == IntPtr.Zero)
            {
                return false;
            }

            source = (IMFMediaSource)Marshal.GetObjectForIUnknown(raw);

            if (MediaFoundation.MFCreateSourceReaderFromMediaSource(source, IntPtr.Zero, out reader) != 0 || reader is null)
            {
                return false;
            }

            IMFMediaType native;

            if (reader.GetNativeMediaType(0, 0, out native) != 0 || native is null)
            {
                return false;
            }

            Guid major;
            var isVideo = native.GetMajorType(out major) == 0 && major == MediaFoundation.MediaTypeVideo;

            Marshal.ReleaseComObject(native);
            return isVideo;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (reader is not null)
            {
                Marshal.ReleaseComObject(reader);
            }

            if (source is not null)
            {
                Marshal.ReleaseComObject(source);
            }
        }
    }

    /// <summary>
    /// Коды конкуренции за устройство: Media Foundation сообщает ими, что камерой
    /// уже пользуется другой процесс. Отказ системы (0x80070005) в этот список не
    /// входит: он не проходит со временем, и ждать его бессмысленно.
    /// </summary>
    private static readonly int[] ContentionErrors =
    [
        unchecked((int)0xC00D36B5), // MF_E_NOTACCEPTING
        unchecked((int)0xC00D3EA3), // MF_E_VIDEO_RECORDING_DEVICE_PREEMPTED
        unchecked((int)0xC00D3EA2), // MF_E_VIDEO_RECORDING_DEVICE_INVALIDATED
        unchecked((int)0xC00D36CF), // MF_E_RT_UNAVAILABLE
        unchecked((int)0x80070020), // ERROR_SHARING_VIOLATION
        unchecked((int)0x800700AA), // ERROR_BUSY
    ];

    /// <summary>Сколько ждёт открытие камеры освобождения устройства.</summary>
    private static readonly TimeSpan ContentionBudget = TimeSpan.FromSeconds(4);

    /// <summary>Пауза между попытками открыть устройство.</summary>
    private static readonly TimeSpan ContentionDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Попытка считается быстрой, если Media Foundation отказал сразу. Долгое
    /// ожидание означает, что устройство держит другой процесс: повтор тогда не
    /// поможет, а лишь затянет включение камеры.
    /// </summary>
    private static readonly TimeSpan FastAttempt = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Код последней системной ошибки при открытии устройства: HRESULT, который
    /// вернула Windows (например, 0x80070005 — доступ запрещён). Ноль — ошибок не было.
    /// </summary>
    public int LastError { get; private set; }

    /// <summary>
    /// Открывает источник, повторяя попытку, если устройство занято другим
    /// процессом: Media Foundation сообщает о конкуренции кодом
    /// MF_E_NOTACCEPTING, и через пару секунд устройство освобождается.
    /// </summary>
    private int ActivateSource(out IntPtr raw)
    {
        var iid = typeof(IMFMediaSource).GUID;
        var deadline = DateTime.UtcNow + ContentionBudget;

        while (true)
        {
            raw = IntPtr.Zero;
            var attemptStart = DateTime.UtcNow;
            var error = _activate.ActivateObject(ref iid, out raw);

            if (error == 0 && raw != IntPtr.Zero)
            {
                return 0;
            }

            // Повтор имеет смысл только при быстром отказе: долгое ожидание
            // означает, что устройство держит другой процесс, и повтор лишь затянет
            // включение камеры.
            var fast = DateTime.UtcNow - attemptStart < FastAttempt;

            if (!IsContention(error) || !fast || DateTime.UtcNow >= deadline)
            {
                return error;
            }

            Thread.Sleep(ContentionDelay);
        }
    }

    /// <summary>
    /// Код ошибки означает конкуренцию за устройство, а не отказ системы:
    /// такой отказ проходит со временем, и попытку стоит повторить.
    /// </summary>
    internal static bool IsContention(int error)
    {
        foreach (var candidate in ContentionErrors)
        {
            if (error == candidate)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Открывает устройство и запускает чтение кадров.</summary>
    public bool Start()
    {
        if (_disposed || _running)
        {
            return _running;
        }

        try
        {
            IntPtr raw;

            var activateError = ActivateSource(out raw);

            if (activateError != 0 || raw == IntPtr.Zero)
            {
                LastError = activateError;
                return false;
            }

            _source = (IMFMediaSource)Marshal.GetObjectForIUnknown(raw);

            var readerError = MediaFoundation.MFCreateSourceReaderFromMediaSource(_source, IntPtr.Zero, out var reader);

            if (readerError != 0 || reader is null)
            {
                LastError = readerError;
                return false;
            }

            _reader = reader;

            // Видеопоток нужен явно: иначе читатель ничего не отдаёт.
            reader.SetStreamSelection(0, true);

            if (!TrySetMediaType(reader))
            {
                return false;
            }

            _running = true;
            _thread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "roy-camera-mf",
            };

            _thread.Start();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Согласует формат кадра с источником: современные камеры отдают NV12,
    /// а кадр приводится к BGRA в продукте.
    /// </summary>
    private bool TrySetMediaType(IMFSourceReader reader)
    {
        var nv12 = SelectNativeSize(reader, MediaFoundation.VideoFormatNv12);

        if (nv12 is not null && TryApplyType(reader, MediaFoundation.VideoFormatNv12, nv12.Value.Width, nv12.Value.Height))
        {
            _format = FrameFormat.Nv12;
            _width = nv12.Value.Width;
            _height = nv12.Value.Height;
            return true;
        }

        var rgb32 = SelectNativeSize(reader, MediaFoundation.VideoFormatRgb32);

        if (rgb32 is not null && TryApplyType(reader, MediaFoundation.VideoFormatRgb32, rgb32.Value.Width, rgb32.Value.Height))
        {
            _format = FrameFormat.Rgb32;
            _width = rgb32.Value.Width;
            _height = rgb32.Value.Height;
            _stride = rgb32.Value.Width * 4;
            return true;
        }

        // Запасной путь: предпочтительные размеры в RGB32.
        foreach (var size in PreferredSizes)
        {
            if (TryApplyType(reader, MediaFoundation.VideoFormatRgb32, size.Width, size.Height))
            {
                _format = FrameFormat.Rgb32;
                _width = size.Width;
                _height = size.Height;
                _stride = size.Width * 4;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Размер кадра, который устройство отдаёт в указанном формате: сначала
    /// предпочтительные размеры, затем любой поддерживаемый.
    /// </summary>
    private static (int Width, int Height)? SelectNativeSize(IMFSourceReader reader, Guid subtype)
    {
        var sizes = new List<(int Width, int Height)>();

        for (uint index = 0; index < 16; index++)
        {
            IMFMediaType? native;

            try
            {
                if (reader.GetNativeMediaType(0, index, out native) != 0 || native is null)
                {
                    break;
                }
            }
            catch (Exception)
            {
                break;
            }

            try
            {
                var subtypeKey = MediaFoundation.AttributeSubtype;
                var sizeKey = MediaFoundation.AttributeFrameSize;

                Guid subtypeValue;
                ulong packed;

                if (native.GetGUID(ref subtypeKey, out subtypeValue) != 0 ||
                    subtypeValue != subtype ||
                    native.GetUINT64(ref sizeKey, out packed) != 0)
                {
                    continue;
                }

                // MF_MT_FRAME_SIZE: ширина — старшие 32 бита, высота — младшие.
                var width = (int)(packed >> 32);
                var height = (int)(packed & 0xFFFFFFFF);

                if (width <= 0 || height <= 0)
                {
                    continue;
                }

                sizes.Add((width, height));
            }
            finally
            {
                Marshal.ReleaseComObject(native);
            }
        }

        foreach (var preferred in PreferredSizes)
        {
            foreach (var size in sizes)
            {
                if (size.Width == preferred.Width && size.Height == preferred.Height)
                {
                    return size;
                }
            }
        }

        return sizes.Count > 0 ? sizes[0] : null;
    }

    /// <summary>Просит у источника конкретный формат кадра.</summary>
    private static bool TryApplyType(IMFSourceReader reader, Guid subtype, int width, int height)
    {
        IMFMediaType? type = null;

        try
        {
            if (MediaFoundation.MFCreateMediaType(out type) != 0 || type is null)
            {
                return false;
            }

            var major = MediaFoundation.MediaTypeVideo;
            var subtypeKey = MediaFoundation.AttributeSubtype;
            var majorKey = MediaFoundation.AttributeMajorType;
            var size = MediaFoundation.AttributeFrameSize;

            type.SetGUID(ref majorKey, ref major);
            type.SetGUID(ref subtypeKey, ref subtype);

            // MF_MT_FRAME_SIZE: ширина — старшие 32 бита, высота — младшие.
            type.SetUINT64(ref size, ((ulong)(uint)width << 32) | (uint)height);

            // Частоту кадров не задаём: устройство сообщает её нестандартно
            // (1/1966080 секунды), и запрос частоты источник отвергает.
            return reader.SetCurrentMediaType(0, IntPtr.Zero, type) == 0;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (type is not null)
            {
                Marshal.ReleaseComObject(type);
            }
        }
    }

    /// <summary>Фоновый поток: читает образцы и хранит последний кадр.</summary>
    private void ReadLoop()
    {
        EnsureComInitialized();

        try
        {
            while (_running)
            {
                IMFSample? sample = null;

                try
                {
                    var reader = _reader;

                    if (reader is null)
                    {
                        break;
                    }

                    reader.ReadSample(0, 0, out _, out _, out _, out sample);

                    if (sample is null)
                    {
                        continue;
                    }

                    if (sample.ConvertToContiguousBuffer(out var buffer) == 0 && buffer is not null)
                    {
                        try
                        {
                            CopyFrame(buffer);
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(buffer);
                        }
                    }
                }
                catch (Exception)
                {
                    // Повреждённый кадр не должен прерывать захват.
                }
                finally
                {
                    if (sample is not null)
                    {
                        Marshal.ReleaseComObject(sample);
                    }
                }
            }
        }
        finally
        {
            MediaFoundation.CoUninitialize();
        }
    }

    /// <summary>Копирует образец в буфер BGRA.</summary>
    private void CopyFrame(IMFMediaBuffer buffer)
    {
        if (buffer.Lock(out var data, out var maxLength, out var currentLength) != 0 || data == IntPtr.Zero)
        {
            return;
        }

        byte[] source;

        try
        {
            var length = Math.Min(currentLength, maxLength);

            if (length <= 0)
            {
                return;
            }

            source = new byte[length];
            Marshal.Copy(data, source, 0, length);
        }
        finally
        {
            buffer.Unlock();
        }

        var pixels = _format == FrameFormat.Nv12
            ? ConvertNv12ToBgra(source)
            : ConvertRgb32ToBgra(source);

        if (pixels is null)
        {
            return;
        }

        lock (_gate)
        {
            _frame = pixels;
        }
    }

    /// <summary>
    /// Приводит кадр NV12 (плоскость Y и чередующийся UV) к BGRA по BT.601.
    /// </summary>
    private byte[]? ConvertNv12ToBgra(byte[] source)
    {
        var width = _width;
        var height = _height;

        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var minimum = width * height * 3 / 2;

        if (source.Length < minimum)
        {
            return null;
        }

        // Шаг строки обычно равен ширине, но драйвер может его выровнять.
        var stride = width;

        if (source.Length > minimum)
        {
            var candidate = (int)((long)source.Length * 2 / (3 * height));

            if (candidate > stride &&
                candidate % 2 == 0 &&
                (long)candidate * height * 3 / 2 == source.Length)
            {
                stride = candidate;
            }
        }

        var pixels = new byte[width * height * 4];
        var chromaOffset = stride * height;

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * stride;
            var chromaRow = chromaOffset + ((y / 2) * stride);
            var target = y * width * 4;

            for (var x = 0; x < width; x++)
            {
                var luma = source[rowOffset + x];
                var chromaIndex = chromaRow + (x & ~1);
                var u = source[chromaIndex];
                var v = source[chromaIndex + 1];

                var yTerm = LumaTable[luma];

                var r = (yTerm + ChromaRed[v] + 128) >> 8;
                var g = (yTerm + ChromaGreen[u] + ChromaGreenV[v] + 128) >> 8;
                var b = (yTerm + ChromaBlue[u] + 128) >> 8;

                var index = target + (x * 4);

                pixels[index] = (byte)Clamp(b);
                pixels[index + 1] = (byte)Clamp(g);
                pixels[index + 2] = (byte)Clamp(r);
                pixels[index + 3] = 255;
            }
        }

        return pixels;
    }

    /// <summary>Приводит кадр RGB32 (B, G, R, X) к BGRA.</summary>
    private byte[]? ConvertRgb32ToBgra(byte[] source)
    {
        var width = _width;
        var height = _height;

        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var stride = _stride > 0 ? _stride : width * 4;

        if (source.Length < stride * height)
        {
            return null;
        }

        var pixels = new byte[width * height * 4];

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * stride;
            var target = y * width * 4;

            for (var x = 0; x < width; x++)
            {
                var from = rowOffset + (x * 4);
                var to = target + (x * 4);

                pixels[to] = source[from];
                pixels[to + 1] = source[from + 1];
                pixels[to + 2] = source[from + 2];
                pixels[to + 3] = 255;
            }
        }

        return pixels;
    }

    private static int[] BuildLumaTable()
    {
        var table = new int[256];

        for (var i = 0; i < table.Length; i++)
        {
            table[i] = 298 * (i - 16);
        }

        return table;
    }

    private static int[] BuildChromaTable(int coefficient)
    {
        var table = new int[256];

        for (var i = 0; i < table.Length; i++)
        {
            table[i] = coefficient * (i - 128);
        }

        return table;
    }

    private static int Clamp(int value) => value < 0 ? 0 : value > 255 ? 255 : value;

    /// <summary>Последний кадр: пиксели BGRA, плотно, сверху вниз.</summary>
    public bool TryCapture(out byte[] pixels, out int width, out int height)
    {
        lock (_gate)
        {
            if (_frame is null)
            {
                pixels = [];
                width = 0;
                height = 0;
                return false;
            }

            pixels = _frame;
            width = _width;
            height = _height;
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _running = false;

        try
        {
            _thread?.Join(500);
        }
        catch (Exception)
        {
        }

        if (_reader is not null)
        {
            try
            {
                Marshal.ReleaseComObject(_reader);
            }
            catch (Exception)
            {
            }

            _reader = null;
        }

        if (_source is not null)
        {
            try
            {
                Marshal.ReleaseComObject(_source);
            }
            catch (Exception)
            {
            }

            _source = null;
        }

        // Активатор источника освобождает владелец списка устройств:
        // после неудачной попытки открытия с ним ещё можно повторить.
    }
}
