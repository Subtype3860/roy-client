using Roy.Platform.Abstractions;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Запасной источник кадров: детерминированный узор вместо камеры.
/// Используется, когда камера на устройстве недоступна, и в автоматических проверках.
/// </summary>
public sealed class SyntheticCameraCapture : ICameraCapture
{
    private readonly int _width;
    private readonly int _height;
    private readonly string _deviceName;
    private int _frame;

    public SyntheticCameraCapture(int width = 640, int height = 360, string deviceName = "Тестовый узор (камеры нет)")
    {
        _width = width;
        _height = height;
        _deviceName = deviceName;
    }

    public bool IsAvailable => true;

    /// <summary>Запасной узор готов сразу: перечислять нечего.</summary>
    public bool IsReady => true;

    /// <summary>У запасного узора нет системных ошибок.</summary>
    public int LastStartError => 0;

    public IReadOnlyList<string> Devices => ["Тестовый узор"];

    /// <summary>Имя источника: в следе звонка видно, что камера настоящая или запасная.</summary>
    public string DeviceName => _deviceName;

    public bool Start(int deviceIndex = 0) => true;

    public void Stop()
    {
    }

    public bool TryCapture(out byte[] pixels, out int width, out int height)
    {
        _frame++;
        pixels = new byte[_width * _height * 4];

        for (var y = 0; y < _height; y++)
        {
            for (var x = 0; x < _width; x++)
            {
                var offset = ((y * _width) + x) * 4;
                pixels[offset] = (byte)((x + (_frame * 4)) & 0xFF);
                pixels[offset + 1] = (byte)(y & 0xFF);
                pixels[offset + 2] = (byte)((_frame * 8) & 0xFF);
                pixels[offset + 3] = 0xFF;
            }
        }

        width = _width;
        height = _height;
        return true;
    }

    public void Rotate()
    {
    }
}

/// <summary>
/// Запасной источник звука: тестовый сигнал 440 Гц, когда микрофон недоступен.
/// </summary>
public sealed class SyntheticMicrophoneCapture : IMicrophoneCapture
{
    private readonly int _sampleRate;
    private readonly int _channels;
    private int _position;

    public SyntheticMicrophoneCapture(int sampleRate = 48_000, int channels = 2)
    {
        _sampleRate = sampleRate;
        _channels = channels;
    }

    public bool IsAvailable => true;

    /// <summary>Имя источника: в следе звонка видно, что микрофон настоящий или запасной.</summary>
    public string DeviceName => "Тестовый сигнал 440 Гц (микрофона нет)";

    public bool Start() => true;

    public void Stop() => _position = 0;

    public bool TryRead(out short[] pcm)
    {
        var frames = _sampleRate / 50;
        pcm = new short[frames * _channels];

        for (var i = 0; i < frames; i++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 440 * (_position + i) / _sampleRate) * 4000);

            for (var c = 0; c < _channels; c++)
            {
                pcm[(i * _channels) + c] = value;
            }
        }

        _position += frames;
        return true;
    }
}

/// <summary>Вывод звука без устройства: пакеты принимаются, но не звучат.</summary>
public sealed class SilentAudioPlayback : IAudioPlayback
{
    public bool IsAvailable => false;

    /// <summary>Имя источника: вывода звука на устройстве нет.</summary>
    public string DeviceName => "Без звука (устройства вывода нет)";

    public bool Start() => false;

    public void Stop()
    {
    }

    public void Play(short[] pcm)
    {
    }

    public void SetMuted(bool muted)
    {
    }
}
