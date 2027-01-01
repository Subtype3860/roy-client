using AVFoundation;
using CoreFoundation;
using CoreGraphics;
using CoreMedia;
using CoreVideo;
using Foundation;
using Roy.Core.Camera;
using Roy.Platform.Abstractions;

namespace Roy.Ios;

/// <summary>
/// Захват камеры на iOS и iPadOS: AVFoundation (§4.2, §4.3).
///
/// Кадр приходит в буфере BGRA, поэтому переводить его не нужно: только
/// поворот под портретную ориентацию. Доступ к камере запрашивается
/// на время звонка и отпускается вместе с ним (CA-08).
/// </summary>
public sealed class IosCameraCapture : ICameraCapture, IDisposable
{
    /// <summary>Тип носителя видео: стандартный код AVFoundation.</summary>
    private static readonly NSString VideoMediaType = new("vide");

    private readonly object _gate = new();
    private readonly List<string> _devices = [];

    private AVCaptureSession? _session;
    private AVCaptureVideoDataOutput? _output;
    private FrameDelegate? _delegate;
    private byte[]? _frame;
    private int _width;
    private int _height;
    private bool _rotated;
    private bool _disposed;

    public IosCameraCapture()
    {
        foreach (var device in ListCaptureDevices())
        {
            _devices.Add(device);
        }
    }

    /// <summary>Камеры устройства: имена доступных видеоустройств.</summary>
    public static IReadOnlyList<string> ListCaptureDevices()
    {
        var result = new List<string>();

        try
        {
            var devices = AVCaptureDevice.GetDevices(VideoMediaType);
            foreach (var device in devices)
            {
                if (!CameraPolicy.IsScreenCaptureDevice(device.LocalizedName))
                {
                    result.Add(device.LocalizedName);
                }
            }
        }
        catch (Exception)
        {
            // Перечисление не удалось: устройств нет, сработает запасной источник.
        }

        return result;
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

    /// <summary>Код последней системной ошибки: на iOS — код NSError.</summary>
    public int LastStartError { get; private set; }

    /// <summary>Код ошибки открытия камеры строкой либо пустая строка.</summary>
    public string LastStartErrorText =>
        LastStartError == 0 ? string.Empty : "errno " + LastStartError;

    public bool Start(int deviceIndex = 0)
    {
        if (_disposed || deviceIndex < 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (_session is not null)
            {
                return true;
            }

            var device = AVCaptureDevice.GetDevices(VideoMediaType).ElementAtOrDefault(deviceIndex);
            if (device is null)
            {
                return false;
            }

            var input = AVCaptureDeviceInput.FromDevice(device, out var error);
            if (input is null)
            {
                LastStartError = (int)(error?.Code ?? -1);
                return false;
            }

            var session = new AVCaptureSession();
            session.BeginConfiguration();

            if (session.CanAddInput(input))
            {
                session.AddInput(input);
            }

            var output = new AVCaptureVideoDataOutput
            {
                AlwaysDiscardsLateVideoFrames = true,
            };

            var capture = new FrameDelegate();
            capture.FrameReady = OnFrame;

            if (session.CanAddOutput(output))
            {
                session.AddOutput(output);
            }

            session.CommitConfiguration();

            // Кадры приходят в портретной ориентации: без поворота картинка лежит сбоку.
            var connection = output.ConnectionFromMediaType(VideoMediaType);
            if (connection is not null && connection.SupportsVideoOrientation)
            {
                connection.VideoOrientation = AVCaptureVideoOrientation.Portrait;
            }

            output.SetSampleBufferDelegate(capture, DispatchQueue.MainQueue);
            session.StartRunning();

            _delegate = capture;
            _output = output;
            _session = session;
            return true;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_session is not null)
            {
                _session.StopRunning();
            }

            _output?.SetSampleBufferDelegate(null, null);
            _delegate?.Dispose();
            _delegate = null;
            _output = null;
            _session = null;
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

    /// <summary>Кадр из буфера видеовыхода: буфер копируется в BGRA.</summary>
    private void OnFrame(byte[] pixels, int width, int height)
    {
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
    }

    /// <summary>
    /// Приёмник кадров AVCaptureVideoDataOutput: метод с меткой [Export]
    /// связывается с протоколом AVCaptureVideoDataOutputSampleBufferDelegate.
    /// </summary>
    private sealed class FrameDelegate : AVCaptureVideoDataOutputSampleBufferDelegate
    {
        /// <summary>Готовый кадр: BGRA, ширина и высота.</summary>
        public Action<byte[], int, int>? FrameReady { get; set; }

        [Export("captureOutput:didOutputSampleBuffer:fromConnection:")]
        public override void DidOutputSampleBuffer(
            AVCaptureOutput captureOutput,
            CMSampleBuffer sampleBuffer,
            AVCaptureConnection connection)
        {
            if (FrameReady is null)
            {
                return;
            }

            if (sampleBuffer.GetImageBuffer() is not CVPixelBuffer pixelBuffer)
            {
                return;
            }

            var width = (int)pixelBuffer.Width;
            var height = (int)pixelBuffer.Height;
            var bytesPerRow = (int)pixelBuffer.BytesPerRow;

            if (width <= 0 || height <= 0)
            {
                return;
            }

            var pixels = new byte[width * height * 4];

            CVPixelBuffer.LockPixelBuffer(pixelBuffer, CVPixelBufferLock.ReadOnly);
            try
            {
                var address = pixelBuffer.BaseAddress;
                if (address == IntPtr.Zero)
                {
                    return;
                }

                for (var row = 0; row < height; row++)
                {
                    Marshal.Copy(
                        address + (row * bytesPerRow),
                        pixels,
                        row * width * 4,
                        width * 4);
                }
            }
            finally
            {
                CVPixelBuffer.UnlockPixelBuffer(pixelBuffer);
            }

            FrameReady(pixels, width, height);
        }
    }
}
