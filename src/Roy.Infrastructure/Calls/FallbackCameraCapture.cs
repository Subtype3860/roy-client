using Roy.Platform.Abstractions;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Камера с честным откатом: если настоящее устройство найдено, но система не
/// даёт его открыть, источником кадров становится тестовый узор, а имя
/// источника прямо говорит, что это замена (CA-08).
/// </summary>
public sealed class FallbackCameraCapture : ICameraCapture, IDisposable
{
    private readonly ICameraCapture _primary;
    private readonly ICameraCapture _fallback;
    private bool _useFallback;

    public FallbackCameraCapture(ICameraCapture primary, ICameraCapture fallback)
    {
        _primary = primary;
        _fallback = fallback;
    }

    /// <summary>Устройство найдено: настоящая камера доступна для выбора.</summary>
    public bool IsAvailable => _primary.IsAvailable;

    /// <summary>Готовность настоящей камеры: пока она ищется, модуль не готов.</summary>
    public bool IsReady => _primary.IsReady;

    /// <summary>Код ошибки открытия настоящей камеры: по нему видно, чем она отказала.</summary>
    public int LastStartError => _useFallback ? _fallback.LastStartError : _primary.LastStartError;

    public IReadOnlyList<string> Devices => _primary.Devices;

    /// <summary>Имя реально используемого источника.</summary>
    public string DeviceName => _useFallback ? _fallback.DeviceName : _primary.DeviceName;

    public bool Start(int deviceIndex = 0)
    {
        if (_primary.Start(deviceIndex))
        {
            _useFallback = false;
            return true;
        }

        _useFallback = true;
        return _fallback.Start(deviceIndex);
    }

    public void Stop()
    {
        _primary.Stop();
        _fallback.Stop();
    }

    public bool TryCapture(out byte[] pixels, out int width, out int height)
    {
        if (_useFallback)
        {
            return _fallback.TryCapture(out pixels, out width, out height);
        }

        return _primary.TryCapture(out pixels, out width, out height);
    }

    public void Rotate()
    {
        _primary.Rotate();
        _fallback.Rotate();
    }

    public void Dispose()
    {
        (_primary as IDisposable)?.Dispose();
        (_fallback as IDisposable)?.Dispose();
    }
}
