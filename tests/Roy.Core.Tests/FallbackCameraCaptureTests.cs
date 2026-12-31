using Roy.Infrastructure.Calls;
using Roy.Platform.Abstractions;

namespace Roy.Core.Tests;

/// <summary>
/// Запасной источник кадров: пока настоящая камера не открылась, кадры идут от
/// узора с честным названием, а после открытия источником становится камера.

/// </summary>
public sealed class FallbackCameraCaptureTests
{
    /// <summary>Метка кадра настоящей камеры: запасной узор такого значения не даёт.</summary>
    private const byte CameraMarker = 200;

    /// <summary>Заглушка камеры: открывается с задержкой или отказывает кодом ошибки.</summary>
    private sealed class FakeCamera : ICameraCapture
    {
        private readonly bool _canOpen;
        private readonly int _delayMilliseconds;
        private readonly int _error;

        public FakeCamera(bool canOpen, int delayMilliseconds = 0, int error = 0)
        {
            _canOpen = canOpen;
            _delayMilliseconds = delayMilliseconds;
            _error = error;
        }

        public int StartCalls { get; private set; }

        public bool IsAvailable => true;

        public bool IsReady => true;

        public int LastStartError => _canOpen ? 0 : _error;

        public IReadOnlyList<string> Devices => ["Камера"];

        public string DeviceName => "Камера";

        public bool Start(int deviceIndex = 0)
        {
            StartCalls++;
            Thread.Sleep(_delayMilliseconds);
            return _canOpen;
        }

        public void Stop()
        {
        }

        public bool TryCapture(out byte[] pixels, out int width, out int height)
        {
            pixels = [CameraMarker, CameraMarker, CameraMarker, 255];
            width = 1;
            height = 1;
            return true;
        }

        public void Rotate()
        {
        }
    }

    /// <summary>
    /// Камера не открылась: кадры идут от запасного узора, имя источника честно
    /// говорит, что это замена (CA-08), а код отказа камеры виден в модуле.
    /// </summary>
    [Fact]
    public void Неудача_в_открытии_камеры_оставляет_запасной_узор()
    {
        var camera = new FakeCamera(canOpen: false, error: unchecked((int)0x80070005));
        using var capture = new FallbackCameraCapture(
            camera,
            new SyntheticCameraCapture(2, 2, "Тестовый узор (камера не открылась)"));

        Assert.True(capture.Start());
        Assert.True(capture.TryCapture(out var pixels, out _, out _));

        Assert.NotEqual(CameraMarker, pixels[0]);
        Assert.Equal("Тестовый узор (камера не открылась)", capture.DeviceName);

        WaitFor(() => camera.StartCalls > 0, TimeSpan.FromSeconds(10));
        WaitFor(() => capture.LastStartError != 0, TimeSpan.FromSeconds(10));

        Assert.Equal(unchecked((int)0x80070005), capture.LastStartError);
    }

    /// <summary>
    /// Камера открывается позже: как только она готова, источником кадров
    /// становится настоящая камера, а не запасной узор.
    /// </summary>
    [Fact]
    public void Открытие_камеры_в_фоне_переключает_источник_кадров()
    {
        var camera = new FakeCamera(canOpen: true, delayMilliseconds: 300);
        using var capture = new FallbackCameraCapture(
            camera,
            new SyntheticCameraCapture(2, 2, "Тестовый узор (камера не открылась)"));

        Assert.True(capture.Start());

        // Пока камера открывается, кадры идут от узора.
        Assert.True(capture.TryCapture(out var pattern, out _, out _));
        Assert.NotEqual(CameraMarker, pattern[0]);

        WaitFor(() => capture.DeviceName == "Камера", TimeSpan.FromSeconds(10));

        Assert.True(capture.TryCapture(out var real, out _, out _));
        Assert.Equal(CameraMarker, real[0]);
        Assert.Equal("Камера", capture.DeviceName);
    }

    /// <summary>Ждёт выполнения условия.</summary>
    private static void WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);

        while (DateTime.UtcNow < deadline && !condition())
        {
            Thread.Sleep(20);
        }
    }
}
