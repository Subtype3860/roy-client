using System.Runtime.InteropServices;

namespace Roy.Infrastructure.Calls;

/// <summary>Источник кадров: захват экрана или тестовый узор (§5.10, модули захвата).</summary>
public interface IScreenSource
{
    int Width { get; }

    int Height { get; }

    /// <summary>Снимает кадр; пиксели — BGRA, плотно, сверху вниз.</summary>
    bool TryCapture(out byte[] pixels);
}

/// <summary>
/// Захват экрана на Windows: GDI (BitBlt) без внешних библиотек.
/// На других ОС модуль захвата подключается отдельно (§4.2, §4.3).
/// </summary>
public sealed class WindowsScreenSource : IScreenSource, IDisposable
{
    private const int SrcCopy = 0x00CC0020;
    private const int DibRgb = 0;
    private const int ScreenWidth = 0;
    private const int ScreenHeight = 1;

    private readonly IntPtr _screenDc;
    private readonly IntPtr _memoryDc;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _previous;
    private bool _disposed;

    public WindowsScreenSource()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Захват экрана в этой сборке доступен на Windows.");
        }

        Width = Math.Max(1, GetSystemMetrics(ScreenWidth));
        Height = Math.Max(1, GetSystemMetrics(ScreenHeight));

        _screenDc = GetDC(IntPtr.Zero);
        _memoryDc = CreateCompatibleDC(_screenDc);
        _bitmap = CreateCompatibleBitmap(_screenDc, Width, Height);
        _previous = SelectObject(_memoryDc, _bitmap);
    }

    public int Width { get; }

    public int Height { get; }

    public bool TryCapture(out byte[] pixels)
    {
        pixels = [];

        if (_disposed || _memoryDc == IntPtr.Zero || _bitmap == IntPtr.Zero)
        {
            return false;
        }

        if (!BitBlt(_memoryDc, 0, 0, Width, Height, _screenDc, 0, 0, SrcCopy))
        {
            return false;
        }

        var info = new BITMAPINFO
        {
            Header = new BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                Width = Width,
                Height = -Height,
                Planes = 1,
                BitCount = 32,
                Compression = DibRgb,
            },
        };

        var buffer = new byte[Width * Height * 4];
        var lines = GetDIBits(_memoryDc, _bitmap, 0, (uint)Height, buffer, ref info, DibRgb);
        if (lines == 0)
        {
            return false;
        }

        pixels = buffer;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_memoryDc != IntPtr.Zero && _previous != IntPtr.Zero)
        {
            SelectObject(_memoryDc, _previous);
        }

        if (_bitmap != IntPtr.Zero)
        {
            DeleteObject(_bitmap);
        }

        if (_memoryDc != IntPtr.Zero)
        {
            DeleteDC(_memoryDc);
        }

        if (_screenDc != IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, _screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER Header;
        public uint Colors;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, int rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFO info, uint usage);
}

/// <summary>
/// Тестовый узор: детерминированная картинка вместо захвата экрана.
/// Используется в тестах и на платформах без модуля захвата.
/// </summary>
public sealed class SyntheticScreenSource : IScreenSource
{
    private int _frame;

    public SyntheticScreenSource(int width = 640, int height = 360)
    {
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    public bool TryCapture(out byte[] pixels)
    {
        _frame++;
        pixels = new byte[Width * Height * 4];

        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var offset = ((y * Width) + x) * 4;
                pixels[offset] = (byte)((x + _frame * 4) & 0xFF);
                pixels[offset + 1] = (byte)(y & 0xFF);
                pixels[offset + 2] = (byte)((_frame * 8) & 0xFF);
                pixels[offset + 3] = 0xFF;
            }
        }

        return true;
    }
}
