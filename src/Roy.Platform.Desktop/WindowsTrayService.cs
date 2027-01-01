using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Значок в системном трее и системные уведомления на Windows (CA-06, ST-02).
///
/// Значок живёт в отдельном потоке с циклом сообщений: Windows присылает
/// щелчки и меню в окно, которому принадлежит значок, а такого окна у
/// Avalonia нет. Поток трея ничего не знает про интерфейс — события отдаются
/// наружу, а решение принимает уже интерфейс.
///
/// Трей включается только по явному действию пользователя (§4.3): по умолчанию
/// приложение живёт, только пока открыто окно.
/// </summary>
public sealed class WindowsTrayService : ITrayIcon, ISystemNotifier, IDisposable
{
    private const int IconId = 1;
    private const uint WmApp = 0x8000;
    private const uint TrayCallback = WmApp + 1;
    private const uint CommandMessage = WmApp + 2;
    private const uint QuitMessage = WmApp + 3;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifInfo = 0x00000001;

    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmDestroy = 0x0002;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    private const int ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint LrDefaultSize = 0x00000040;
    private const int IdiApplication = 32512;
    private const int HwndMessage = -3; // HWND_MESSAGE: окно только для сообщений

    private readonly ConcurrentQueue<TrayCommand> _commands = new();
    private readonly WindowProc _wndProc;
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _windowReady = new(false);

    private Thread? _thread;
    private IntPtr _window;
    private IntPtr _icon;
    private volatile bool _visible;
    private bool _disposed;

    public WindowsTrayService()
    {
        // Делегат должен жить всё время работы значка, иначе адрес обработчика
        // станет недействительным и Windows перестанет звать окно.
        _wndProc = OnWindowMessage;
    }

    /// <summary>Поддерживается ли трей на этой платформе.</summary>
    public bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>Значок показан: приложение может жить без окна.</summary>
    public bool IsVisible => _visible;

    /// <summary>Пользователь открыл приложение из трея.</summary>
    public event Action? OpenRequested;

    /// <summary>Пользователь попросил завершить приложение.</summary>
    public event Action? ExitRequested;

    /// <summary>Показывает значок в трее с подсказкой.</summary>
    public void Show(string tooltip)
    {
        if (!IsSupported || _disposed)
        {
            return;
        }

        EnsureThread();
        _commands.Enqueue(new TrayCommand(TrayCommandKind.ShowIcon, tooltip, null));
        Post(CommandMessage);
    }

    /// <summary>Убирает значок из трея.</summary>
    public void Hide()
    {
        if (!IsSupported || _disposed)
        {
            return;
        }

        EnsureThread();
        _commands.Enqueue(new TrayCommand(TrayCommandKind.HideIcon, null, null));
        Post(CommandMessage);
    }

    /// <summary>
    /// Показывает системное уведомление. Без значка в трее всплывающее
    /// сообщение показать нечем — тогда вызов виден в самом интерфейсе.
    /// </summary>
    public void Show(SystemNotification notification)
    {
        if (!IsSupported || _disposed)
        {
            return;
        }

        EnsureThread();
        _commands.Enqueue(new TrayCommand(TrayCommandKind.Notification, null, notification));
        Post(CommandMessage);
    }

    /// <summary>Останавливает поток трея и убирает значок.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Post(QuitMessage);
    }

    /// <summary>Поднимает поток трея с циклом сообщений.</summary>
    private void EnsureThread()
    {
        lock (_gate)
        {
            if (_thread is not null)
            {
                return;
            }

            _thread = new Thread(RunTray)
            {
                IsBackground = true,
                Name = "Roy.Tray",
            };

            _thread.Start();
        }

        // Окно трея создаётся в своём потоке: без него командам некуда идти.
        if (!_windowReady.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new TimeoutException("Окно трея не создалось: системный значок недоступен.");
        }
    }

    /// <summary>Отправляет команду в поток трея.</summary>
    private void Post(uint message)
    {
        var window = _window;
        if (window == IntPtr.Zero)
        {
            return;
        }

        Native.PostMessage(window, message, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Цикл сообщений окна трея.</summary>
    private void RunTray()
    {
        var instance = Native.GetModuleHandle(null);
        var className = "RoyTrayWindow";

        var windowClass = new WindowClass
        {
            Size = Marshal.SizeOf<WindowClass>(),
            WindowProc = _wndProc,
            Instance = instance,
            ClassName = className,
        };

        Native.RegisterClassEx(ref windowClass);

        _window = Native.CreateWindowEx(
            0,
            className,
            "Рой",
            0,
            0,
            0,
            0,
            0,
            new IntPtr(HwndMessage),
            IntPtr.Zero,
            instance,
            IntPtr.Zero);

        // Команды ждут готовности окна, иначе они уйдут в пустоту.
        _windowReady.Set();

        while (true)
        {
            var result = Native.GetMessage(out var message, IntPtr.Zero, 0, 0);

            if (result is 0 or -1)
            {
                break;
            }

            Native.TranslateMessage(ref message);
            Native.DispatchMessage(ref message);
        }
    }

    /// <summary>Обработчик сообщений окна трея.</summary>
    private IntPtr OnWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case TrayCallback:
                OnTrayCallback(lParam);
                return IntPtr.Zero;

            case CommandMessage:
                ProcessCommands();
                return IntPtr.Zero;

            case QuitMessage:
                RemoveIcon();
                Native.PostQuitMessage(0);
                return IntPtr.Zero;

            case WmDestroy:
                RemoveIcon();
                Native.PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return Native.DefWindowProc(hwnd, message, wParam, lParam);
        }
    }

    /// <summary>Щелчок по значку: открыть приложение или показать меню.</summary>
    private void OnTrayCallback(IntPtr lParam)
    {
        var mouseMessage = (uint)lParam.ToInt64();

        if (mouseMessage is WmLButtonUp or WmLButtonDblClk)
        {
            OpenRequested?.Invoke();
            return;
        }

        if (mouseMessage == WmRButtonUp)
        {
            ShowMenu();
        }
    }

    /// <summary>Меню значка: открыть приложение или завершить его.</summary>
    private void ShowMenu()
    {
        var menu = Native.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        Native.AppendMenu(menu, MfString, 1, "Показать Рой");
        Native.AppendMenu(menu, MfSeparator, 0, null);
        Native.AppendMenu(menu, MfString, 2, "Выход");

        Native.GetCursorPos(out var point);
        Native.SetForegroundWindow(_window);

        var command = Native.TrackPopupMenu(
            menu,
            TpmRightButton | TpmReturnCmd,
            point.X,
            point.Y,
            0,
            _window,
            IntPtr.Zero);

        Native.DestroyMenu(menu);

        if (command == 1)
        {
            OpenRequested?.Invoke();
        }
        else if (command == 2)
        {
            ExitRequested?.Invoke();
        }
    }

    /// <summary>Выполняет команды, накопленные из других потоков.</summary>
    private void ProcessCommands()
    {
        while (_commands.TryDequeue(out var command))
        {
            switch (command.Kind)
            {
                case TrayCommandKind.ShowIcon:
                    AddIcon(command.Tooltip ?? string.Empty);
                    break;

                case TrayCommandKind.HideIcon:
                    RemoveIcon();
                    break;

                case TrayCommandKind.Notification when command.Notification is { } notification:
                    ShowBalloon(notification);
                    break;
            }
        }
    }

    /// <summary>Добавляет значок в трей.</summary>
    private void AddIcon(string tooltip)
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }

        _icon = _icon == IntPtr.Zero ? LoadApplicationIcon() : _icon;

        var data = new NotifyIconData
        {
            Size = Marshal.SizeOf<NotifyIconData>(),
            Window = _window,
            Id = IconId,
            Flags = NifMessage | NifIcon | NifTip,
            CallbackMessage = TrayCallback,
            Icon = _icon,
            Tip = Truncate(tooltip, 127),
        };

        if (Native.Shell_NotifyIcon(NimAdd, ref data))
        {
            _visible = true;
        }
    }

    /// <summary>Убирает значок из трея.</summary>
    private void RemoveIcon()
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }

        var data = new NotifyIconData
        {
            Size = Marshal.SizeOf<NotifyIconData>(),
            Window = _window,
            Id = IconId,
        };

        Native.Shell_NotifyIcon(NimDelete, ref data);
        _visible = false;
    }

    /// <summary>Показывает всплывающее уведомление Windows.</summary>
    private void ShowBalloon(SystemNotification notification)
    {
        if (!_visible || _window == IntPtr.Zero)
        {
            // Без значка в трее всплывающее сообщение показать нечем.
            return;
        }

        var data = new NotifyIconData
        {
            Size = Marshal.SizeOf<NotifyIconData>(),
            Window = _window,
            Id = IconId,
            Flags = NifInfo,
            Info = Truncate(notification.Text, 255),
            InfoTitle = Truncate(notification.Title, 63),
            InfoFlags = NiifInfo,
            Timeout = 10000,
        };

        Native.Shell_NotifyIcon(NimModify, ref data);
    }

    /// <summary>Значок приложения из файла программы; при неудаче — системный.</summary>
    private static IntPtr LoadApplicationIcon()
    {
        var path = Environment.ProcessPath;

        if (!string.IsNullOrEmpty(path))
        {
            var icon = Native.LoadImage(IntPtr.Zero, path, ImageIcon, 0, 0, LrLoadFromFile | LrDefaultSize);
            if (icon != IntPtr.Zero)
            {
                return icon;
            }
        }

        return Native.LoadIcon(IntPtr.Zero, IdiApplication);
    }

    private static string Truncate(string value, int length)
        => value.Length <= length ? value : value[..length];

    private enum TrayCommandKind
    {
        ShowIcon,
        HideIcon,
        Notification,
    }

    private sealed record TrayCommand(TrayCommandKind Kind, string? Tooltip, SystemNotification? Notification);

    private delegate IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public int Size;
        public int Style;
        [MarshalAs(UnmanagedType.FunctionPtr)]
        public WindowProc WindowProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public IntPtr MenuName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string ClassName;
        public IntPtr IconSmall;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public IntPtr Window;
        public int Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
        public int State;
        public int StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;
        public uint Timeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Value;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Point;
    }

    private static class Native
    {
        [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ushort RegisterClassEx(ref WindowClass windowClass);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowEx(
            int exStyle,
            string className,
            string windowName,
            uint style,
            int x,
            int y,
            int width,
            int height,
            IntPtr parent,
            IntPtr menu,
            IntPtr instance,
            IntPtr param);

        [DllImport("user32.dll")]
        public static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern bool DestroyMenu(IntPtr menu);

        [DllImport("user32.dll")]
        public static extern int GetMessage(out Message message, IntPtr hwnd, uint filterMin, uint filterMax);

        [DllImport("user32.dll")]
        public static extern bool TranslateMessage(ref Message message);

        [DllImport("user32.dll")]
        public static extern IntPtr DispatchMessage(ref Message message);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int exitCode);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll")]
        public static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
        public static extern bool AppendMenu(IntPtr menu, uint flags, IntPtr id, string? text);

        [DllImport("user32.dll")]
        public static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr param);

        [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)]
        public static extern IntPtr LoadImage(IntPtr instance, string name, int type, int width, int height, uint load);

        [DllImport("user32.dll", EntryPoint = "LoadIconW")]
        public static extern IntPtr LoadIcon(IntPtr instance, int id);

        [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
        public static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

        [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string? moduleName);
    }
}
