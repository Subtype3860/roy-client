using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Встроенный плеер видео в ленте (§5.8, PL-01…PL-04): кадр, управление
/// воспроизведением, перемотка, звук и полноэкранный режим. Внешний плеер
/// и браузер не открываются.
/// </summary>
public sealed partial class WebmPlayerViewModel : ViewModelBase, IDisposable
{
    private readonly WebmPlayer _player;
    private readonly Func<IMediaPlaybackSource?> _sourceFactory;
    private readonly bool _verified;

    private IMediaPlaybackSource? _source;
    private DispatcherTimer? _timer;
    private DispatcherTimer? _retryTimer;
    private int _retrySeconds;

    /// <summary>Причина отказа, если кадр показать не удалось.</summary>
    private string? _error;

    /// <summary>Последний декодированный кадр.</summary>
    [ObservableProperty]
    private Bitmap? _frame;

    /// <summary>Сообщение под кадром: буферизация или причина отказа.</summary>
    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _hasStatus;

    /// <summary>Позиция перемотки в промиллетах длительности.</summary>
    [ObservableProperty]
    private double _seekPosition;

    /// <summary>Громкость: 0…1.</summary>
    [ObservableProperty]
    private double _volume = 1;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isBuffering;

    /// <summary>Пользователь перетаскивает ползунок: позицию не обновляем.</summary>
    [ObservableProperty]
    private bool _isSeeking;

    [ObservableProperty]
    private string _timeLabel = "0:00 / 0:00";

    /// <summary>Подпись кнопки воспроизведения.</summary>
    [ObservableProperty]
    private string _playLabel = "▶";

    /// <summary>Подпись кнопки звука.</summary>
    [ObservableProperty]
    private string _muteLabel = "звук";

    public WebmPlayerViewModel(
        WebmPlayer player,
        Func<IMediaPlaybackSource?> sourceFactory,
        bool verified,
        string title = "")
    {
        _player = player;
        _sourceFactory = sourceFactory;
        _verified = verified;
        Title = title;

        _player.FrameReady += OnFrameReady;
        _player.StateChanged += OnStateChanged;
    }

    /// <summary>Заголовок плеера: описание вложения.</summary>
    public string Title { get; }

    /// <summary>Открывает файл из кэша раздачи (PL-01).</summary>
    public async Task InitializeAsync()
    {
        var source = _sourceFactory();
        if (source is null)
        {
            // Файла ещё нет: ждём докачивания и повторяем попытку открыть его (PL-02).
            SetStatus("Файл ещё не скачан: видео появится после загрузки по P2P.");
            StartRetry();
            return;
        }

        _source = source;

        if (!await _player.OpenAsync(source, _verified).ConfigureAwait(true))
        {
            SetError(_player.ErrorMessage ?? "Файл нельзя показать.");
            return;
        }

        // Файл открыт: прежняя ошибка больше не мешает.
        _error = null;
        ApplyStatus(string.Empty);
    }

    /// <summary>Сколько ждать файл перед отказом, секунды.</summary>
    private const int RetryLimitSeconds = 60;

    /// <summary>Повторная попытка открыть файл: он приходит по P2P (PL-02).</summary>
    private void StartRetry()
    {
        _retryTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _retryTimer.Tick -= OnRetryTick;
        _retryTimer.Tick += OnRetryTick;
        _retryTimer.Start();
    }

    /// <summary>Останавливает ожидание файла.</summary>
    private void StopRetry()
    {
        _retryTimer?.Stop();
    }

    private void OnRetryTick(object? sender, EventArgs e) => _ = RetryTickAsync();

    /// <summary>
    /// Файл мог уже прийти: открываем его и снимаем ожидание. Если файл не
    /// пришёл за минуту, показываем честную причину и ждём следующей попытки.
    /// </summary>
    private async Task RetryTickAsync()
    {
        if (_source is not null)
        {
            StopRetry();
            return;
        }

        _retrySeconds++;
        if (_retrySeconds > RetryLimitSeconds)
        {
            StopRetry();
            SetError("Файл не скачан: проверьте сеть и условия передач в разделе «Хранилище».");
            return;
        }

        var source = _sourceFactory();
        if (source is null)
        {
            return;
        }

        _source = source;
        StopRetry();

        if (!await _player.OpenAsync(source, _verified).ConfigureAwait(true))
        {
            SetError(_player.ErrorMessage ?? "Файл нельзя показать.");
            return;
        }

        _error = null;
        ApplyStatus(string.Empty);
    }

    /// <summary>Воспроизведение или пауза (PL-03).</summary>
    [RelayCommand]
    private void TogglePlayPause() => _player.TogglePlayPause();

    /// <summary>Перемотка к выбранной позиции (PL-03).</summary>
    [RelayCommand]
    private void Seek(double position)
    {
        var duration = _player.DurationMs;
        if (duration <= 0)
        {
            return;
        }

        _player.Seek((long)(position / 1000d * duration));
    }

    /// <summary>Заглушение звука (PL-03).</summary>
    [RelayCommand]
    private void ToggleMute()
    {
        _player.ToggleMute();
        MuteLabel = _player.IsMuted ? "без звука" : "звук";
    }

    /// <summary>Полноэкранный режим (PL-03).</summary>
    [RelayCommand]
    private void ToggleFullScreen() => _player.ToggleFullScreen();

    partial void OnVolumeChanged(double value) => _player.SetVolume(value);

    private void OnFrameReady(object? sender, DecodedVideoFrame frame)
    {
        try
        {
            var bitmap = ToBitmap(frame);
            if (bitmap is null)
            {
                SetError($"Кадр не показан: неверный размер буфера ({frame.Bgra.Length} байт вместо {frame.Width * frame.Height * 4}).");
                return;
            }

            Frame = bitmap;
        }
        catch (Exception ex)
        {
            SetError("Кадр не показан: " + ex.Message);
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        IsPlaying = _player.State == PlaybackState.Playing;
        IsBuffering = _player.State == PlaybackState.Buffering;
        PlayLabel = IsPlaying ? "❚❚" : "▶";

        switch (_player.State)
        {
            case PlaybackState.Buffering:
                SetStatus("Буферизация: куски ещё докачиваются по P2P.");
                break;

            case PlaybackState.Ended:
                SetStatus("Ролик закончился.");
                break;

            case PlaybackState.Error:
                SetError(_player.ErrorMessage ?? "Файл нельзя показать.");
                break;
        }

        UpdateTime();
    }

    /// <summary>Обновляет подпись времени и положение ползунка.</summary>
    public void UpdateTime()
    {
        TimeLabel = $"{Format(_player.PositionMs)} / {Format(_player.DurationMs)}";

        if (!IsSeeking && _player.DurationMs > 0)
        {
            SeekPosition = _player.PositionMs * 1000d / _player.DurationMs;
        }
    }

    /// <summary>
    /// Обычное сообщение под кадром. Сообщение об ошибке не затирается:
    /// причина отказа должна оставаться видимой.
    /// </summary>
    private void SetStatus(string message)
    {
        if (_error is not null && message.Length > 0)
        {
            return;
        }

        ApplyStatus(message);
    }

    /// <summary>Причина отказа: остаётся на экране до следующего открытия файла.</summary>
    private void SetError(string message)
    {
        _error = message;
        ApplyStatus(message);
    }

    private void ApplyStatus(string message)
    {
        StatusMessage = message;
        HasStatus = !string.IsNullOrEmpty(message);
    }

    private static string Format(long milliseconds)
    {
        var total = (int)(milliseconds / 1000);
        return $"{total / 60}:{total % 60:00}";
    }

    /// <summary>Кадр BGRA превращается в изображение интерфейса.</summary>
    private static Bitmap? ToBitmap(DecodedVideoFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0)
        {
            return null;
        }

        var needed = frame.Width * frame.Height * 4;
        if (frame.Bgra.Length < needed)
        {
            return null;
        }

        var bitmap = new WriteableBitmap(
            new PixelSize(frame.Width, frame.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);

        using (var buffer = bitmap.Lock())
        {
            // Кадр копируется построчно: шаг строки в буфере может быть больше ширины.
            var rowBytes = frame.Width * 4;
            for (var row = 0; row < frame.Height; row++)
            {
                Marshal.Copy(
                    frame.Bgra,
                    row * rowBytes,
                    (IntPtr)(buffer.Address + (row * buffer.RowBytes)),
                    rowBytes);
            }
        }

        return bitmap;
    }

    /// <summary>Останавливает таймер и освобождает ресурсы плеера.</summary>
    public void Dispose()
    {
        _timer?.Stop();
        _timer = null;

        _retryTimer?.Stop();
        _retryTimer = null;

        _player.FrameReady -= OnFrameReady;
        _player.StateChanged -= OnStateChanged;
        _player.Close();

        (_source as IDisposable)?.Dispose();
        _source = null;
    }

    /// <summary>Тик воспроизведения: кадры обновляются из фонового потока (PL-03).</summary>
    private void OnTimerTick(object? sender, EventArgs e)
    {
        _ = TickAsync();
    }

    private async Task TickAsync()
    {
        try
        {
            await _player.AdvanceAsync().ConfigureAwait(true);
            UpdateTime();
        }
        catch (Exception ex)
        {
            // Ошибка одного кадра не прерывает воспроизведение: причина видна в подписи.
            SetError("Ошибка воспроизведения: " + ex.Message);
        }
    }

    partial void OnIsPlayingChanged(bool value)
    {
        if (value)
        {
            _timer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick -= OnTimerTick;
            _timer.Tick += OnTimerTick;
            _timer.Start();
        }
        else
        {
            _timer?.Stop();
        }
    }
}
