namespace Roy.Platform.Abstractions;

/// <summary>Платформенное хранилище секретов: DPAPI, Keychain, Keystore, libsecret (§4.2).</summary>
public interface ISecretStore
{
    /// <summary>Защищает байты секрета ключом ОС.</summary>
    byte[] Protect(byte[] plaintext);

    /// <summary>Снимает защиту; возвращает null, если секрет недоступен или повреждён.</summary>
    byte[]? Unprotect(byte[] protectedData);

    string Description { get; }
}

/// <summary>Пути приложения: приватный каталог данных и кэша (§5.6).</summary>
public interface IAppPaths
{
    /// <summary>Корень приватных данных: внутри него лежат каталоги data и cache.</summary>
    string RootDirectory { get; }

    string DataDirectory { get; }

    string CacheDirectory { get; }

    string DatabasePath { get; }
}

/// <summary>Фоновая работа: трей, FGS, BGTaskScheduler (§4.3).</summary>
public interface IBackgroundRunner
{
    bool IsBackgroundSupported { get; }

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>Разрешения и доступ к камере/микрофону/уведомлениям (§4.3).</summary>
public interface IPermissionService
{
    Task<bool> EnsureCameraAsync(CancellationToken cancellationToken = default);

    Task<bool> EnsureMicrophoneAsync(CancellationToken cancellationToken = default);

    Task<bool> EnsureNotificationsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Захват камеры: кадры BGRA, плотно, сверху вниз (§4.2, §4.3).
/// Доступ к камере запрашивается только на время звонка (CA-08, §10.4).
/// </summary>
public interface ICameraCapture
{
    /// <summary>Доступна ли камера на устройстве.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Готов ли модуль: перечисление устройств завершено. Пока модуль не готов,
    /// <see cref="IsAvailable"/> может быть ложным — устройство ещё ищется в фоне.
    /// </summary>
    bool IsReady { get; }

    /// <summary>
    /// Код последней системной ошибки при открытии камеры (HRESULT Windows).
    /// Ноль — ошибок не было. Нужен, чтобы в следе звонка было видно, чем именно
    /// камера отказала.
    /// </summary>
    int LastStartError { get; }

    /// <summary>Устройства захвата: имя и описание.</summary>
    IReadOnlyList<string> Devices { get; }

    /// <summary>Имя выбранного устройства: показывается в интерфейсе и в следе звонка.</summary>
    string DeviceName { get; }

    /// <summary>Включает захват; false — устройство не запущено.</summary>
    bool Start(int deviceIndex = 0);

    /// <summary>Выключает захват и освобождает устройство.</summary>
    void Stop();

    /// <summary>Снимает последний кадр; пиксели — BGRA, сверху вниз.</summary>
    bool TryCapture(out byte[] pixels, out int width, out int height);

    /// <summary>Поворачивает изображение на 90 градусов (CA-07).</summary>
    void Rotate();
}

/// <summary>
/// Захват микрофона: PCM 48 кГц, стерео (профиль звонка §5.10).
/// Доступ к микрофону запрашивается только на время звонка (CA-08).
/// </summary>
public interface IMicrophoneCapture
{
    /// <summary>Доступен ли микрофон на устройстве.</summary>
    bool IsAvailable { get; }

    /// <summary>Имя выбранного устройства: показывается в интерфейсе и в следе звонка.</summary>
    string DeviceName { get; }

    /// <summary>Включает захват; false — устройство не запущено.</summary>
    bool Start();

    /// <summary>Выключает захват и освобождает устройство.</summary>
    void Stop();

    /// <summary>Читает накопленный звук; пустой массив — звука пока нет.</summary>
    bool TryRead(out short[] pcm);
}

/// <summary>
/// Воспроизведение звука собеседника: PCM 48 кГц, стерео.
/// Звук выводится только во время звонка (CA-08).
/// </summary>
public interface IAudioPlayback
{
    /// <summary>Доступен ли вывод звука на устройстве.</summary>
    bool IsAvailable { get; }

    /// <summary>Имя выбранного устройства: показывается в интерфейсе и в следе звонка.</summary>
    string DeviceName { get; }

    /// <summary>Включает воспроизведение; false — устройство не запущено.</summary>
    bool Start();

    /// <summary>Выключает воспроизведение и освобождает устройство.</summary>
    void Stop();

    /// <summary>Выводит очередь PCM.</summary>
    void Play(short[] pcm);

    /// <summary>Заглушает вывод: пакеты принимаются, но не звучат.</summary>
    void SetMuted(bool muted);
}
