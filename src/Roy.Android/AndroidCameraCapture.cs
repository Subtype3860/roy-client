using Android.Content;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Media;
using Android.OS;
using Roy.Core.Camera;
using Roy.Platform.Abstractions;
using SkiaSharp;

namespace Roy.Android;

/// <summary>
/// Захват камеры на Android: Camera2 (§4.2, §4.3).
///
/// Кадр берётся в формате JPEG и переводится в BGRA встроенным декодером:
/// это один путь и для всех камер, независимо от формата, который умеет
/// отдавать конкретное устройство. Доступ к камере запрашивается на время
/// звонка и отпускается вместе с ним (CA-08).
/// </summary>
public sealed class AndroidCameraCapture : ICameraCapture, IDisposable
{
    /// <summary>Объектив обращён от пользователя (задняя камера).</summary>
    private const int LensFacingBack = 1;

    private readonly object _gate = new();
    private readonly List<string> _devices = [];

    private CameraManager? _manager;
    private CameraDevice? _device;
    private ImageReader? _reader;
    private CaptureSession? _session;
    private byte[]? _frame;
    private int _width;
    private int _height;
    private bool _rotated;
    private bool _disposed;

    public AndroidCameraCapture()
    {
        try
        {
            var context = Android.App.Application.Context;
            _manager = (CameraManager?)context.GetSystemService(Context.CameraService);
        }
        catch (Exception)
        {
            // Служба камеры недоступна: устройств нет, сработает запасной источник.
            _manager = null;
        }

        foreach (var id in ListCameraIds())
        {
            _devices.Add(id);
        }
    }

    /// <summary>Идентификаторы камер устройства.</summary>
    private IReadOnlyList<string> ListCameraIds()
    {
        var result = new List<string>();

        if (_manager is null)
        {
            return result;
        }

        try
        {
            foreach (var id in _manager.CameraIdList)
            {
                if (!IsFrontCamera(id))
                {
                    result.Add(id);
                }
            }
        }
        catch (Exception)
        {
            // Перечисление не удалось: устройств нет.
        }

        return result;
    }

    /// <summary>Передняя камера не используется: для звонка берётся основная.</summary>
    private bool IsFrontCamera(string id)
    {
        try
        {
            var characteristics = _manager!.GetCameraCharacteristics(id);
            var facing = characteristics.Get(CameraCharacteristics.LensFacing);
            if (facing is { Count: > 0 } && facing[0] != LensFacingBack)
            {
                return true;
            }
        }
        catch (Exception)
        {
            // Характеристики недоступны: считаем камеру основной.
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

    /// <summary>Перечисление камер выполняется сразу: оно быстрое.</summary>
    public bool IsReady => true;

    public IReadOnlyList<string> Devices
    {
        get
        {
            lock (_gate)
            {
                return _devices.ToArray();
            }
        }
    }

    public string DeviceName
    {
        get
        {
            lock (_gate)
            {
                return _devices.Count > 0 ? _devices[0] : string.Empty;
            }
        }
    }

    /// <summary>Код последней системной ошибки: код исключения Camera2.</summary>
    public int LastStartError { get; private set; }

    /// <summary>Код ошибки открытия камеры строкой либо пустая строка.</summary>
    public string LastStartErrorText =>
        LastStartError == 0 ? string.Empty : "errno " + LastStartError;

    public bool Start(int deviceIndex = 0)
    {
        if (_disposed || deviceIndex < 0 || _manager is null)
        {
            return false;
        }

        lock (_gate)
        {
            if (_device is not null)
            {
                return true;
            }

            if (deviceIndex >= _devices.Count)
            {
                return false;
            }

            try
            {
                var reader = ImageReader.NewInstance(
                    CameraPolicy.CallFrameWidth,
                    CameraPolicy.CallFrameHeight,
                    ImageFormatType.Jpeg,
                    2);

                reader.SetOnImageAvailableListener(new FrameListener(OnFrame), new Handler(Looper.MainLooper));

                var opened = new CameraOpened(this);
                _manager.OpenCamera(_devices[deviceIndex], opened, new Handler(Looper.MainLooper));

                // Камера открывается асинхронно: ждём результат, иначе звонок ушёл бы
                // с запасным узором из-за нетерпения (CA-08).
                if (!opened.Wait(TimeSpan.FromSeconds(10)))
                {
                    LastStartError = -1;
                    reader.Dispose();
                    return false;
                }

                if (opened.Camera is null)
                {
                    LastStartError = opened.ErrorCode;
                    reader.Dispose();
                    return false;
                }

                _reader = reader;
                _device = opened.Camera;

                var session = new SessionOpened();
                _device.CreateCaptureSession(
                    [reader.Surface],
                    session,
                    new Handler(Looper.MainLooper));

                if (!session.Wait(TimeSpan.FromSeconds(10)) || session.Session is null)
                {
                    LastStartError = -1;
                    Stop();
                    return false;
                }

                _session = session.Session;

                var request = _device.CreateCaptureRequest(CameraTemplate.Preview);
                request.AddTarget(reader.Surface);
                request.Set(CaptureRequest.ControlMode, (int)CaptureRequest.ControlModeAuto);

                _session.SetRepeatingRequest(request.Build(), null, new Handler(Looper.MainLooper));
                return true;
            }
            catch (Exception ex)
            {
                LastStartError = ex.HResult;
                Stop();
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            try
            {
                _session?.StopRepeating();
                _session?.Dispose();
            }
            catch (Exception)
            {
                // Сессия уже закрыта системой.
            }

            _session = null;
            _reader?.Dispose();
            _reader = null;
            _device?.Dispose();
            _device = null;
            _frame = null;
        }
    }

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

    /// <summary>Кадр из JPEG: расшифровка встроенным декодером и перевод в BGRA.</summary>
    private void OnFrame(byte[] jpeg)
    {
        byte[]? pixels = null;
        var width = 0;
        var height = 0;

        try
        {
            using var source = SKBitmap.Decode(jpeg);
            if (source is null)
            {
                return;
            }

            width = source.Width;
            height = source.Height;

            using var target = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888));
            using var canvas = new SKCanvas(target);
            canvas.DrawBitmap(source, 0, 0);

            pixels = target.Bytes;
        }
        catch (Exception)
        {
            // Кадр не расшифровался: следующий кадр будет следующим.
            return;
        }

        if (pixels is null || pixels.Length < width * height * 4)
        {
            return;
        }

        lock (_gate)
        {
            _frame = pixels;
            _width = width;
            _height = height;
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
        _manager = null;
    }

    /// <summary>Обратный вызов открытия камеры: результат ждёт вызывающий поток.</summary>
    private sealed class CameraOpened : CameraDevice.StateCallback
    {
        private readonly ManualResetEventSlim _opened = new(false);
        private readonly AndroidCameraCapture _owner;

        public CameraOpened(AndroidCameraCapture owner)
        {
            _owner = owner;
        }

        /// <summary>Открытая камера.</summary>
        public CameraDevice? Camera { get; private set; }

        /// <summary>Код ошибки открытия.</summary>
        public int ErrorCode { get; private set; }

        /// <summary>Ждать результата открытия.</summary>
        public bool Wait(TimeSpan timeout) => _opened.Wait(timeout);

        public override void OnOpened(CameraDevice camera)
        {
            Camera = camera;
            _opened.Set();
        }

        public override void OnDisconnected(CameraDevice camera)
        {
            ErrorCode = -2;
            _opened.Set();
        }

        public override void OnError(CameraDevice camera, CameraAccessException error)
        {
            ErrorCode = error == null ? -3 : (int)error.GetReason();
            _opened.Set();
        }
    }

    /// <summary>Обратный вызов создания сессии захвата.</summary>
    private sealed class SessionOpened : ICaptureSessionStateCallback
    {
        private readonly ManualResetEventSlim _created = new(false);

        /// <summary>Сессия захвата.</summary>
        public CaptureSession? Session { get; private set; }

        /// <summary>Ждать результата создания сессии.</summary>
        public bool Wait(TimeSpan timeout) => _created.Wait(timeout);

        public void OnConfigured(CaptureSession session)
        {
            Session = session;
            _created.Set();
        }

        public void OnConfigureFailed(CaptureSession session)
        {
            _created.Set();
        }
    }

    /// <summary>Приёмник кадров из ImageReader.</summary>
    private sealed class FrameListener : Java.Lang.Object, IImageReaderOnImageAvailableListener
    {
        private readonly Action<byte[]> _onFrame;

        public FrameListener(Action<byte[]> onFrame)
        {
            _onFrame = onFrame;
        }

        public void OnImageAvailable(ImageReader reader)
        {
            try
            {
                using var image = reader.AcquireLatestImage();
                if (image is null)
                {
                    return;
                }

                var plane = image.GetPlanes();
                if (plane is null || plane.Length == 0)
                {
                    return;
                }

                var buffer = plane[0].Buffer;
                if (buffer is null)
                {
                    return;
                }

                var data = new byte[buffer.Remaining()];
                buffer.Get(data);
                _onFrame(data);
            }
            catch (Exception)
            {
                // Кадр не прочитан: следующий кадр будет следующим.
            }
        }
    }
}
