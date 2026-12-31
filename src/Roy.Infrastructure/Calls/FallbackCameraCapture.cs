using Roy.Platform.Abstractions;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Камера с честным откатом: если настоящее устройство найдено, но система не
/// даёт его открыть, источником кадров становится тестовый узор, а имя
/// источника прямо говорит, что это замена (CA-08).
///
/// Настоящая камера открывается в фоне: пока камера не готова, кадры идут от
/// запасного узора, а когда устройство открывается, источником становится
/// настоящая камера.
/// </summary>
public sealed class FallbackCameraCapture : ICameraCapture, IDisposable
{
    private readonly ICameraCapture _primary;
    private readonly ICameraCapture _fallback;
    private readonly object _gate = new();

    private bool _primaryReady;
    private bool _stopped;

    public FallbackCameraCapture(ICameraCapture primary, ICameraCapture fallback)
    {
        _primary = primary;
        _fallback = fallback;
    }

    /// <summary>Устройство найдено: настоящая камера доступна для выбора.</summary>
    public bool IsAvailable => _primary.IsAvailable;

    /// <summary>Готовность настоящей камеры: пока она ищется, модуль не готов.</summary>
    public bool IsReady => _primary.IsReady;

    /// <summary>
    /// Код ошибки открытия настоящей камеры: пока камера открывается, ошибок нет,
    /// после неудачи — код, которым она отказала.
    /// </summary>
    public int LastStartError => PrimaryReady ? 0 : _primary.LastStartError;

    public IReadOnlyList<string> Devices => _primary.Devices;

    /// <summary>
    /// Имя реально используемого источника: пока настоящая камера не открылась,
    /// это запасной узор с честным названием.
    /// </summary>
    public string DeviceName => PrimaryReady ? _primary.DeviceName : _fallback.DeviceName;

    /// <summary>Открыта ли настоящая камера.</summary>
    private bool PrimaryReady
    {
        get
        {
            lock (_gate)
            {
                return _primaryReady;
            }
        }
    }

    public bool Start(int deviceIndex = 0)
    {
        lock (_gate)
        {
            // Готовность камеры не сбрасывается: включение камеры в звонке
            // вызывается дважды (при ответе и в медиа-шаге), и второй вызов
            // не должен откатывать источник на запасной узор.
            _stopped = false;
        }

        // Запасной узор запускается сразу: кадры в звонке идут без ожидания камеры.
        _fallback.Start(deviceIndex);

        // Настоящая камера открывается в фоне.
        _ = OpenPrimaryAsync(deviceIndex);

        return true;
    }

    /// <summary>Открывает настоящую камеру в фоне и включает её, когда она готова.</summary>
    private async Task OpenPrimaryAsync(int deviceIndex)
    {
        bool started;

        try
        {
            started = await Task.Run(() => _primary.Start(deviceIndex)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Настоящая камера не открылась: остаётся запасной узор.
            return;
        }

        lock (_gate)
        {
            _primaryReady = started;

            if (_stopped && started)
            {
                // Звонок закончился, пока камера открывалась: освобождаем устройство.
                _primaryReady = false;
                _primary.Stop();
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            _primaryReady = false;
        }

        _primary.Stop();
        _fallback.Stop();
    }

    public bool TryCapture(out byte[] pixels, out int width, out int height)
    {
        if (PrimaryReady && _primary.TryCapture(out pixels, out width, out height))
        {
            return true;
        }

        return _fallback.TryCapture(out pixels, out width, out height);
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
