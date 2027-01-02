using Roy.Application.Abstractions;
using Roy.Core.Media;
using Roy.Platform.Abstractions;

namespace Roy.Application.UseCases;

/// <summary>Состояние встроенного плеера (PL-02).</summary>
public enum PlaybackState
{
    /// <summary>Файл не открыт.</summary>
    Idle,

    /// <summary>Недостающие куски ещё не докачаны (PL-02).</summary>
    Buffering,

    /// <summary>Идёт воспроизведение.</summary>
    Playing,

    /// <summary>Воспроизведение остановлено.</summary>
    Paused,

    /// <summary>Файл доказан до конца.</summary>
    Ended,

    /// <summary>Файл нельзя показать: не проверен или не поддержан (PL-04).</summary>
    Error,
}

/// <summary>
/// Встроенный WebM-плеер (§5.8, PL-01…PL-04): свой разбор контейнера, свой декодер,
/// никаких внешних плееров и браузера. Файл берётся из локального кэша раздачи P2P
/// и может быть неполным — тогда показывается состояние буферизации (PL-02).
/// </summary>
public sealed class WebmPlayer
{
    /// <summary>Насколько можно отстать от показа, прежде чем догонять с опорного кадра.</summary>
    private const long MaxCatchUpMs = 1000;

    private readonly IVideoFrameDecoder _videoDecoder;
    private readonly IAudioPacketDecoder? _audioDecoder;
    private readonly IAudioPlayback? _audio;
    private readonly IClock _clock;
    private readonly WebmDemuxer _demuxer = new();

    private IMediaPlaybackSource? _source;
    private WebmTrackInfo? _videoTrack;
    private WebmTrackInfo? _audioTrack;
    private IReadOnlyList<WebmFrame> _videoFrames = [];
    private IReadOnlyList<WebmFrame> _audioFrames = [];

    private long _decodedVideoUntilMs = -1;
    private long _decodedAudioUntilMs = -1;
    private long _playbackStartPositionMs;
    private long _playbackStartClockMs;

    /// <summary>Идёт ли шаг воспроизведения: одновременно шагов быть не может.</summary>
    private int _advancing;

    /// <summary>
    /// После перемотки сначала показывается опорный кадр: полная группа кадров
    /// декодируется следующим шагом, иначе картинка замирает на всё время
    /// декодирования (PL-03, §10.1: отклик перемотки ≤ 300 мс).
    /// </summary>
    private bool _coarseSeekPending;

    public WebmPlayer(
        IVideoFrameDecoder videoDecoder,
        IClock clock,
        IAudioPacketDecoder? audioDecoder = null,
        IAudioPlayback? audio = null)
    {
        _videoDecoder = videoDecoder;
        _clock = clock;
        _audioDecoder = audioDecoder;
        _audio = audio;
    }

    /// <summary>Текущее состояние воспроизведения.</summary>
    public PlaybackState State { get; private set; } = PlaybackState.Idle;

    /// <summary>Позиция в файле, мс.</summary>
    public long PositionMs { get; private set; }

    /// <summary>Длительность файла, мс.</summary>
    public long DurationMs { get; private set; }

    /// <summary>Сколько уже можно посмотреть: конец доступных кусков, мс.</summary>
    public long BufferedMs { get; private set; }

    /// <summary>Громкость: 0…1.</summary>
    public double Volume { get; private set; } = 1;

    /// <summary>Звук заглушён (PL-03).</summary>
    public bool IsMuted { get; private set; }

    /// <summary>Полноэкранный режим (PL-03).</summary>
    public bool IsFullScreen { get; private set; }

    /// <summary>Причина ошибки: понятное пользователю объяснение.</summary>
    public string? ErrorMessage { get; private set; }

    /// <summary>Последний декодированный кадр.</summary>
    public DecodedVideoFrame? CurrentFrame { get; private set; }

    /// <summary>Файл открыт и готов к показу.</summary>
    public bool IsReady => _videoFrames.Count > 0;

    /// <summary>Готов новый кадр: интерфейс рисует его сам.</summary>
    public event EventHandler<DecodedVideoFrame>? FrameReady;

    /// <summary>Изменилось состояние воспроизведения.</summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// Открывает файл из кэша раздачи (PL-01, PL-04). Показываются только файлы,
    /// прошедшие проверку: недоверенный файл не воспроизводится.
    /// </summary>
    public async Task<bool> OpenAsync(
        IMediaPlaybackSource source,
        bool verified,
        CancellationToken cancellationToken = default)
    {
        _source = source;
        _videoFrames = [];
        _audioFrames = [];
        _videoTrack = null;
        _audioTrack = null;
        _decodedVideoUntilMs = -1;
        _decodedAudioUntilMs = -1;
        CurrentFrame = null;
        PositionMs = 0;
        DurationMs = 0;
        BufferedMs = 0;

        if (!verified)
        {
            return Fail("Файл не прошёл проверку: воспроизведение запрещено (PL-04).");
        }

        var data = await Task.Run(
            () => source.Read(0, (int)Math.Min(source.AvailableBytes, int.MaxValue)),
            cancellationToken).ConfigureAwait(true);

        if (data.Length == 0)
        {
            return Fail("Файл ещё не скачан: нет ни одного куска (PL-02).");
        }

        if (!_demuxer.TryStart(data))
        {
            return Fail("Файл не является корректным WebM: структура контейнера нарушена.");
        }

        _demuxer.Append(data);
        ApplyTimeline(_demuxer.Build());

        if (_videoTrack is null || _videoFrames.Count == 0)
        {
            return Fail("В файле нет видеодорожки: показывать нечего.");
        }

        if (!_videoDecoder.Supports(_videoTrack.Codec))
        {
            return Fail($"Кодек {_videoTrack.Codec} не поддерживается встроенным плеером.");
        }

        SetState(PlaybackState.Paused);
        return true;
    }

    /// <summary>Запускает воспроизведение (PL-03).</summary>
    public void Play()
    {
        if (!IsReady || State == PlaybackState.Playing)
        {
            return;
        }

        if (State == PlaybackState.Ended)
        {
            PositionMs = 0;
            _decodedVideoUntilMs = -1;
            _decodedAudioUntilMs = -1;
        }

        _playbackStartPositionMs = PositionMs;
        _playbackStartClockMs = MonotonicMs();
        _audio?.Start();
        SetState(PlaybackState.Playing);
    }

    /// <summary>Останавливает воспроизведение.</summary>
    public void Pause()
    {
        if (State != PlaybackState.Playing)
        {
            return;
        }

        PositionMs = Math.Min(PositionMs, DurationMs);
        _audio?.Stop();
        SetState(PlaybackState.Paused);
    }

    /// <summary>Переключает воспроизведение.</summary>
    public void TogglePlayPause()
    {
        if (State == PlaybackState.Playing)
        {
            Pause();
        }
        else
        {
            Play();
        }
    }

    /// <summary>
    /// Перемотка (PL-03): доступны только проверенные и непрерывно загруженные
    /// куски, поэтому позиция ограничена буфером.
    /// </summary>
    public bool Seek(long positionMs)
    {
        if (!IsReady)
        {
            return false;
        }

        var target = Math.Clamp(positionMs, 0, Math.Max(BufferedMs, 0));
        PositionMs = target;
        _playbackStartPositionMs = target;
        _playbackStartClockMs = MonotonicMs();
        _coarseSeekPending = true;

        // Дальше опорного кадра идти нельзя: опорные кадры нужны декодеру.
        var keyFrame = _videoFrames.LastOrDefault(frame => frame.IsKeyFrame && frame.TimeMs <= target);
        _decodedVideoUntilMs = keyFrame?.TimeMs ?? -1;
        _decodedAudioUntilMs = target;

        return true;
    }

    /// <summary>Громкость: 0…1 (PL-03).</summary>
    public void SetVolume(double value)
    {
        Volume = Math.Clamp(value, 0, 1);
        _audio?.SetMuted(IsMuted || Volume <= 0);
    }

    /// <summary>Заглушение звука (PL-03).</summary>
    public void ToggleMute()
    {
        IsMuted = !IsMuted;
        _audio?.SetMuted(IsMuted);
    }

    /// <summary>Полноэкранный режим (PL-03).</summary>
    public void ToggleFullScreen()
    {
        IsFullScreen = !IsFullScreen;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Шаг воспроизведения: позиция, буферизация и декодирование кадра.
    /// Декодирование идёт в фоновом потоке, интерфейс не блокируется (PL-03).
    /// </summary>
    public async Task AdvanceAsync(CancellationToken cancellationToken = default)
    {
        // Два шага одновременно не идут: чтение файла и декодирование должны идти
        // по очереди, иначе кадры приходят в случайном порядке и картинка
        // «откатывается» назад.
        if (Interlocked.CompareExchange(ref _advancing, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await AdvanceCoreAsync(cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            Volatile.Write(ref _advancing, 0);
        }
    }

    /// <summary>Шаг воспроизведения без защиты от параллельного запуска.</summary>
    private async Task AdvanceCoreAsync(CancellationToken cancellationToken)
    {
        if (State != PlaybackState.Playing)
        {
            return;
        }

        PositionMs = _playbackStartPositionMs + (MonotonicMs() - _playbackStartClockMs);

        if (DurationMs > 0 && PositionMs >= DurationMs)
        {
            PositionMs = DurationMs;
            _audio?.Stop();
            SetState(PlaybackState.Ended);
            return;
        }

        if (PositionMs > BufferedMs)
        {
            // Недостающие куски ещё не пришли: ждём и показываем буферизацию (PL-02).
            await RefreshBufferAsync(cancellationToken).ConfigureAwait(true);
            SetState(PlaybackState.Buffering);
            return;
        }

        // Отстаём от показа: продолжаем с ближайшего опорного кадра, иначе
        // пришлось бы декодировать всю историю подряд и картинка замирала.
        if (_decodedVideoUntilMs >= 0 && PositionMs - _decodedVideoUntilMs > MaxCatchUpMs)
        {
            var keyFrame = _videoFrames.LastOrDefault(frame => frame.IsKeyFrame && frame.TimeMs <= PositionMs);
            if (keyFrame is not null)
            {
                _decodedVideoUntilMs = keyFrame.TimeMs;
            }
        }

        var frame = await Task.Run(() => DecodeUpTo(PositionMs), cancellationToken).ConfigureAwait(true);
        if (frame is not null)
        {
            CurrentFrame = frame;
            FrameReady?.Invoke(this, frame);
        }
    }

    /// <summary>Останавливает плеер и освобождает ресурсы.</summary>
    public void Close()
    {
        _audio?.Stop();
        CurrentFrame = null;
        _source = null;
        SetState(PlaybackState.Idle);
    }

    /// <summary>Перечитывает файл: куски могли докачаться (PL-02).</summary>
    public async Task RefreshBufferAsync(CancellationToken cancellationToken = default)
    {
        var source = _source;
        if (source is null)
        {
            return;
        }

        var data = await Task.Run(
            () => source.Read(0, (int)Math.Min(source.AvailableBytes, int.MaxValue)),
            cancellationToken).ConfigureAwait(true);

        if (data.Length == 0)
        {
            return;
        }

        if (!_demuxer.Started)
        {
            if (!_demuxer.TryStart(data))
            {
                return;
            }
        }

        _demuxer.Append(data);
        ApplyTimeline(_demuxer.Build());
    }

    /// <summary>Декодирует кадры до указанной позиции; звук уходит на устройство.</summary>
    private DecodedVideoFrame? DecodeUpTo(long positionMs)
    {
        var source = _source;
        var track = _videoTrack;
        if (source is null || track is null)
        {
            return null;
        }

        DecodeAudioUpTo(positionMs, source);

        var pending = _videoFrames
            .Where(frame => frame.TimeMs > _decodedVideoUntilMs && frame.TimeMs <= positionMs)
            .ToList();

        if (pending.Count == 0)
        {
            return null;
        }

        // После перемотки начинаем с опорного кадра: без него декодер не пойдёт.
        var first = pending[0];
        if (!first.IsKeyFrame)
        {
            var keyFrame = _videoFrames.LastOrDefault(frame => frame.IsKeyFrame && frame.TimeMs <= first.TimeMs);
            if (keyFrame is not null)
            {
                pending = _videoFrames
                    .Where(frame => frame.TimeMs >= keyFrame.TimeMs && frame.TimeMs <= positionMs)
                    .ToList();
            }
        }

        // После перемотки первым показывается опорный кадр: он декодируется
        // сразу, а остальные кадры группы — следующим шагом (PL-03).
        if (_coarseSeekPending && pending.Count > 1)
        {
            pending = [pending[0]];
            _coarseSeekPending = false;
        }

        DecodedVideoFrame? last = null;

        foreach (var frame in pending)
        {
            var data = ReadFrame(source, frame);
            if (data is null)
            {
                break;
            }

            var decoded = _videoDecoder.Decode(data, track.Width, track.Height);
            if (decoded.Count > 0)
            {
                last = decoded[^1];
            }

            _decodedVideoUntilMs = frame.TimeMs;
        }

        return last;
    }

    /// <summary>Декодирует звуковые пакеты до позиции и выводит их на устройство.</summary>
    private void DecodeAudioUpTo(long positionMs, IMediaPlaybackSource source)
    {
        if (_audioDecoder is null || _audio is null || _audioTrack is null)
        {
            return;
        }

        var pending = _audioFrames
            .Where(frame => frame.TimeMs > _decodedAudioUntilMs && frame.TimeMs <= positionMs)
            .ToList();

        foreach (var frame in pending)
        {
            var data = ReadFrame(source, frame);
            if (data is null)
            {
                break;
            }

            var pcm = _audioDecoder.Decode(data, (int)_audioTrack.SampleRate, Math.Max(1, _audioTrack.Channels));
            _decodedAudioUntilMs = frame.TimeMs;

            if (pcm.Length == 0)
            {
                continue;
            }

            _audio.Play(Scale(pcm, Volume));
        }
    }

    private static short[] Scale(short[] pcm, double volume)
    {
        if (volume >= 0.999)
        {
            return pcm;
        }

        var scaled = new short[pcm.Length];
        for (var index = 0; index < pcm.Length; index++)
        {
            scaled[index] = (short)Math.Clamp(pcm[index] * volume, short.MinValue, short.MaxValue);
        }

        return scaled;
    }

    private byte[]? ReadFrame(IMediaPlaybackSource source, WebmFrame frame)
    {
        if (frame.Length <= 0 || frame.Length > int.MaxValue)
        {
            return null;
        }

        var data = source.Read(frame.Offset, (int)frame.Length);
        return data.Length == (int)frame.Length ? data : null;
    }

    /// <summary>Переносит разобранные дорожки и кадры в состояние плеера.</summary>
    private void ApplyTimeline(WebmTimeline timeline)
    {
        _videoTrack = timeline.VideoTrack;
        _audioTrack = timeline.AudioTrack;

        if (_videoTrack is not null)
        {
            _videoFrames = timeline.FramesOf(_videoTrack.Number);
        }

        if (_audioTrack is not null)
        {
            _audioFrames = timeline.FramesOf(_audioTrack.Number);
        }

        DurationMs = timeline.DurationMs > 0
            ? timeline.DurationMs
            : _videoFrames.Count > 0
                ? _videoFrames[^1].TimeMs + Math.Max(_videoFrames[^1].DurationMs, 1)
                : 0;

        BufferedMs = _videoFrames.Count > 0
            ? _videoFrames[^1].TimeMs + Math.Max(_videoFrames[^1].DurationMs, 1)
            : 0;
    }

    private bool Fail(string message)
    {
        ErrorMessage = message;
        SetState(PlaybackState.Error);
        return false;
    }

    private void SetState(PlaybackState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private long MonotonicMs() => _clock.MonotonicUtcNow.UtcTicks / TimeSpan.TicksPerMillisecond;
}
