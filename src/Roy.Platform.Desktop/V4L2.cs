using System.Runtime.InteropServices;

namespace Roy.Platform.Desktop;

/// <summary>
/// Запросы и структуры Video4Linux2 (linux/videodev2.h). Код собирается на любой
/// ОС: объявления проверяются компилятором, обращения идут только на Linux.
/// </summary>
internal static class V4L2
{
    // Направления ioctl: _IOC_NONE, _IOC_WRITE, _IOC_READ, _IOC_READ|_IOC_WRITE.
    private const int IoctlNone = 0;
    private const int IoctlWrite = 1;
    private const int IoctlRead = 2;
    private const int IoctlReadWrite = 3;

    /// <summary>Тип запросов ioctl: 'V' — video.</summary>
    private const int IoctlType = 'V';

    /// <summary>Устройство умеет захватывать видео.</summary>
    public const int CapVideoCapture = 0x00000001;

    /// <summary>Устройство умеет отдавать кадры потоком (streaming).</summary>
    public const int CapStreaming = 0x04000000;

    /// <summary>Тип буфера: захват видео.</summary>
    public const int BufTypeVideoCapture = 1;

    /// <summary>Буферы живут в памяти, отображённой в адресное пространство.</summary>
    public const int MemoryMmap = 1;

    /// <summary>Тип формата: захват видео.</summary>
    public const int FmtTypeVideoCapture = 1;

    /// <summary>Формат кадра YUYV: два пикселя на четыре байта.</summary>
    public const int FourccYuyv = 0x56595559;

    /// <summary>Формат кадра NV12: плоскость яркости и чередующиеся пары цветности.</summary>
    public const int FourccNv12 = 0x3231564E;

    /// <summary>Файл открывается на чтение и запись.</summary>
    public const int OpenReadWrite = 2;

    /// <summary>Права отображённой памяти: чтение и запись.</summary>
    public const int ProtReadWrite = 3;

    /// <summary>Отображение памяти: общая.</summary>
    public const int MapShared = 1;

    // Номера запросов ioctl (linux/videodev2.h).
    private const int NumberQueryCapability = 0;
    private const int NumberGetFormat = 4;
    private const int NumberSetFormat = 5;
    private const int NumberRequestBuffers = 8;
    private const int NumberQueryBuffer = 9;
    private const int NumberQueueBuffer = 15;
    private const int NumberDequeueBuffer = 17;
    private const int NumberStreamOn = 18;
    private const int NumberStreamOff = 19;

    /// <summary>VIDIOC_QUERYCAP.</summary>
    public static readonly int QueryCapability = Request(IoctlRead, NumberQueryCapability, 36);

    /// <summary>VIDIOC_G_FMT.</summary>
    public static readonly int GetFormat = Request(IoctlReadWrite, NumberGetFormat, 44);

    /// <summary>VIDIOC_S_FMT.</summary>
    public static readonly int SetFormat = Request(IoctlReadWrite, NumberSetFormat, 44);

    /// <summary>VIDIOC_REQBUFS.</summary>
    public static readonly int RequestBuffers = Request(IoctlReadWrite, NumberRequestBuffers, 16);

    /// <summary>VIDIOC_QUERYBUF.</summary>
    public static readonly int QueryBuffer = Request(IoctlReadWrite, NumberQueryBuffer, 56);

    /// <summary>VIDIOC_QBUF.</summary>
    public static readonly int QueueBuffer = Request(IoctlReadWrite, NumberQueueBuffer, 56);

    /// <summary>VIDIOC_DQBUF.</summary>
    public static readonly int DequeueBuffer = Request(IoctlReadWrite, NumberDequeueBuffer, 56);

    /// <summary>VIDIOC_STREAMON.</summary>
    public static readonly int StreamOn = Request(IoctlWrite, NumberStreamOn, 4);

    /// <summary>VIDIOC_STREAMOFF.</summary>
    public static readonly int StreamOff = Request(IoctlWrite, NumberStreamOff, 4);

    /// <summary>Код запроса ioctl: направление, размер структуры, тип и номер.</summary>
    public static int Request(int direction, int number, int size)
        => (direction << 30) | (size << 16) | (IoctlType << 8) | number;

    /// <summary>Возможности устройства: VIDIOC_QUERYCAP.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct V4L2Capability
    {
        /// <summary>Имя устройства: 16 байт.</summary>
        public ulong DeviceLow;

        /// <summary>Продолжение имени устройства.</summary>
        public ulong DeviceHigh;

        /// <summary>Возможности устройства.</summary>
        public uint Capabilities;

        /// <summary>Возможности самого устройства.</summary>
        public uint DeviceCaps;

        /// <summary>Зарезервировано.</summary>
        public uint Reserved0;

        /// <summary>Зарезервировано.</summary>
        public uint Reserved1;

        /// <summary>Зарезервировано.</summary>
        public uint Reserved2;
    }

    /// <summary>Формат кадра: VIDIOC_G_FMT и VIDIOC_S_FMT.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct V4L2Format
    {
        /// <summary>Тип формата: захват видео.</summary>
        public uint Type;

        /// <summary>Код формата кадра.</summary>
        public uint PixelFormat;

        /// <summary>Ширина кадра.</summary>
        public uint Width;

        /// <summary>Высота кадра.</summary>
        public uint Height;

        /// <summary>Порядок чересстрочности.</summary>
        public uint Field;

        /// <summary>Байт в строке.</summary>
        public uint BytesPerLine;

        /// <summary>Размер кадра в байтах.</summary>
        public uint SizeImage;

        /// <summary>Цветовое пространство.</summary>
        public uint ColorSpace;

        /// <summary>Частная часть формата.</summary>
        public uint PixelFormatPriv;

        /// <summary>Зарезервировано.</summary>
        public uint Reserved0;

        /// <summary>Зарезервировано.</summary>
        public uint Reserved1;

        /// <summary>Зарезервировано.</summary>
        public uint Reserved2;
    }

    /// <summary>Запрос буферов: VIDIOC_REQBUFS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct V4L2RequestBuffers
    {
        /// <summary>Число запрошенных буферов.</summary>
        public uint Count;

        /// <summary>Тип буферов.</summary>
        public uint Type;

        /// <summary>Способ размещения буферов.</summary>
        public uint Memory;

        /// <summary>Зарезервировано.</summary>
        public uint Reserved0;

        /// <summary>Зарезервировано.</summary>
        public uint Reserved1;
    }

    /// <summary>Описание буфера: VIDIOC_QUERYBUF, VIDIOC_QBUF, VIDIOC_DQBUF.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct V4L2Buffer
    {
        /// <summary>Номер буфера.</summary>
        public uint Index;

        /// <summary>Тип буфера.</summary>
        public uint Type;

        /// <summary>Число байт с данными.</summary>
        public uint BytesUsed;

        /// <summary>Длина буфера.</summary>
        public uint Length;

        /// <summary>Смещение в отображённой памяти.</summary>
        public uint Offset;

        /// <summary>Метка времени: секунды.</summary>
        public uint TimecodeSec;

        /// <summary>Метка времени: микросекунды.</summary>
        public uint TimecodeUsec;

        /// <summary>Номер кадра.</summary>
        public uint Sequence;

        /// <summary>Способ размещения.</summary>
        public uint Memory;

        /// <summary>Смещение для памяти DMABUF.</summary>
        public uint MOffset;

        /// <summary>Номер кадра в составном потоке.</summary>
        public uint TimecodeFrame;

        /// <summary>Сколько кадров ещё в очереди.</summary>
        public uint Pending;

        /// <summary>Зарезервировано.</summary>
        public int Reserved;
    }

    /// <summary>Вызов ioctl с указателем на структуру возможностей.</summary>
    [DllImport("libc", SetLastError = true, EntryPoint = "ioctl")]
    public static extern int Ioctl(int fd, int request, ref V4L2Capability arg);

    /// <summary>Вызов ioctl с указателем на структуру формата.</summary>
    [DllImport("libc", SetLastError = true, EntryPoint = "ioctl")]
    public static extern int Ioctl(int fd, int request, ref V4L2Format arg);

    /// <summary>Вызов ioctl с указателем на структуру запроса буферов.</summary>
    [DllImport("libc", SetLastError = true, EntryPoint = "ioctl")]
    public static extern int Ioctl(int fd, int request, ref V4L2RequestBuffers arg);

    /// <summary>Вызов ioctl с указателем на структуру буфера.</summary>
    [DllImport("libc", SetLastError = true, EntryPoint = "ioctl")]
    public static extern int Ioctl(int fd, int request, ref V4L2Buffer arg);

    /// <summary>Вызов ioctl с указателем на целое число (включение и выключение потока).</summary>
    [DllImport("libc", SetLastError = true, EntryPoint = "ioctl")]
    public static extern int Ioctl(int fd, int request, ref int arg);

    /// <summary>Открытие файла устройства.</summary>
    [DllImport("libc", SetLastError = true)]
    public static extern int Open(string path, int flags);

    /// <summary>Закрытие файла устройства.</summary>
    [DllImport("libc", SetLastError = true)]
    public static extern int Close(int fd);

    /// <summary>Отображение памяти устройства в адресное пространство.</summary>
    [DllImport("libc", SetLastError = true)]
    public static extern IntPtr Mmap(IntPtr address, uint length, int protection, int flags, int fd, uint offset);

    /// <summary>Отмена отображения памяти.</summary>
    [DllImport("libc", SetLastError = true)]
    public static extern int Munmap(IntPtr address, uint length);
}
