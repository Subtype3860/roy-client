using SIPSorcery.VP9;
using SIPSorceryMedia.Abstractions;
using System.Diagnostics;
using Roy.Application.Abstractions;
using Roy.Core.Media;
using SkiaSharp;

namespace Roy.Infrastructure.Media;

/// <summary>
/// Конвейер конвертации видео (§5.7, MD-02, MD-15): исходник всегда
/// перекодируется в WebM — видеодорожка VP9, аудиодорожка Opus, до 1080p
/// и 30 fps, не длиннее 180 секунд. Проверка исходника и результата — по §5.8.
///
/// Декодирование и кодирование свои (libvpx через SIPSorcery), системный плеер
/// и внешние кодировщики не используются. Исходник в другом контейнере (MP4 и
/// прочие) не читается: для них нужен платформенный декодер, поэтому отказ
/// объясняется пользователю прямо, а не прячется.
/// </summary>
public sealed class WebmVideoPipeline : IVideoPipeline, IDisposable
{
    /// <summary>Частота кадров публикации: не выше 30 fps (§5.7).</summary>
    private const int TargetFrameRate = MediaLimits.MaxVideoFrameRate;

    /// <summary>Опорный кадр раз в две секунды: кластеры не растут.</summary>
    private const int KeyFrameInterval = TargetFrameRate * 2;

    /// <summary>
    /// Допуск частоты исходника: метки времени округлены до миллисекунд,
    /// поэтому 30 fps в файле читаются как 30,3.
    /// </summary>
    private const double FrameRateTolerance = 0.5;

    private readonly IVideoFrameDecoder _decoder;
    private readonly long _budgetMs;
    private readonly object _gate = new();

    public WebmVideoPipeline(IVideoFrameDecoder? decoder = null, long? budgetMs = null)
    {
        _decoder = decoder ?? new Vp9VideoDecoder();
        _budgetMs = budgetMs ?? VideoBudget.DesktopBudgetMs;
    }

    public VideoConversionResult ConvertVideo(byte[] source, VideoEdit? edit = null, MediaEdit? frameEdit = null)
    {
        // Время конвертации измеряется: по нему сверяется бюджет §10.1 (AC-22).
        var watch = Stopwatch.StartNew();

        if (source.Length == 0)
        {
            return Failed("Файл видео пуст.");
        }

        // 1. Исходник проверяется до конвертации (SC-01): неподдерживаемый
        //    файл отклоняется, до публикации и показа он не доходит.
        //    Пределы публикации к исходнику не применяются: длинный ролик
        //    пользователь обрезает сам (MD-17).
        var validation = MediaValidator.ValidateVideoSource(source);
        if (!validation.Accepted)
        {
            return Failed(validation.Error ?? "Файл не прошёл проверку.");
        }

        // 2. Разбор контейнера: дорожки, кадры и длительность.
        var demuxer = new WebmDemuxer();
        if (!demuxer.TryStart(source))
        {
            return Failed("Файл не читается как WebM.");
        }

        demuxer.Append(source);
        var timeline = demuxer.Build();

        var video = timeline.VideoTrack;
        if (video is null)
        {
            return Failed("В файле нет видеодорожки.");
        }

        var trim = edit ?? VideoEdit.None;
        var startMs = Math.Max(0, trim.StartMs);

        // Контейнер объявляет длительность по последней метке времени, поэтому
        // конец ролика считается по последнему кадру вместе с его длиной:
        // иначе последний кадр отсекается.
        var frames = timeline.FramesOf(video.Number);
        var sourceEnd = timeline.DurationMs;
        if (frames.Count > 0)
        {
            sourceEnd = Math.Max(sourceEnd, frames[^1].TimeMs + Math.Max(frames[^1].DurationMs, 1));
        }

        var requestedEnd = trim.EndMs > startMs ? trim.EndMs : sourceEnd;

        // 3. Видео длиннее 3 минут отклоняется: усекать его без согласия
        //    пользователя запрещено (MD-17). Проверяется отрезок, который
        //    пользователь выбрал в редакторе: длинный исходник обрезать можно.
        if (requestedEnd - startMs > MediaLimits.MaxVideoDurationMs)
        {
            return Failed(
                $"Видео длиннее {MediaLimits.MaxVideoDurationMs / 1000} с: обрежьте его в редакторе (MD-17).");
        }

        var endMs = Math.Min(requestedEnd, sourceEnd);

        // 4. Профиль публикации и перекодирование в VP9 (§5.7).
        var keepEvery = KeepEvery(video, frames, startMs, endMs);
        var frameCount = CountFrames(frames, startMs, endMs, keepEvery);

        // Декодировать начинаем с опорного кадра: без него межкадровые
        // кадры не восстановятся.
        var index = IndexOfKeyFrame(frames, startMs);

        // Кодировщик и декодер хранят состояние потока, поэтому конверсия
        // выполняется целиком под замком: один поток на один файл.
        lock (_gate)
        {
            // Профиль выбирается по прогнозу времени конвертации (§10.1, AC-22):
            // если 1080p не укладывается в бюджет, включается 720p, затем 480p;
            // если и это не укладывается — ролик предлагается сократить.
            var choice = ChooseProfile(video, frames, source, startMs, endMs, keepEvery, frameCount, index);
            if (choice.Size is null)
            {
                return Failed(
                    $"Ролик не укладывается в бюджет конвертации ({_budgetMs / 60000} мин): "
                    + $"сократите его до {choice.MaxSeconds} с (AC-22).",
                    choice.Speed);
            }

            // Размер кадра после правки: кадрирование и поворот меняют пропорции,
            // и профиль подбирается уже под исправленный кадр (ME-01…ME-05).
            var normalizedFrame = (frameEdit ?? MediaEdit.None).Normalize();
            var (editedWidth, editedHeight) = FrameTransform.Measure(video.Width, video.Height, normalizedFrame);
            var (width, height) = Fit(editedWidth, editedHeight, choice.Size);

            // Потоки кодировщика выбирает сам libvpx по размеру кадра и числу
            // процессоров: однопоточного кодирования не хватает для бюджета §10.1.
            using var encoder = new VP9Codec(Bitrate(width, height), 8, KeyFrameInterval, 0)
            {
                // Файл кодируется не в реальном времени: частоту задаём сами.
                FrameRate = TargetFrameRate,
            };

            var writer = new WebmWriter(width, height, TargetFrameRate);
            var written = 0;
            var sinceStart = 0;
            var durationMs = 0L;

            for (; index < frames.Count; index++)
            {
                var frame = frames[index];
                if (frame.TimeMs >= endMs)
                {
                    break;
                }

                var data = Slice(source, frame);
                if (data.Length == 0)
                {
                    continue;
                }

                var decoded = _decoder.Decode(data, video.Width, video.Height);
                if (decoded.Count == 0)
                {
                    // Кадр не восстановился: опорного кадра дальше не будет.
                    if (frame.IsKeyFrame)
                    {
                        break;
                    }

                    continue;
                }

                if (frame.TimeMs < startMs)
                {
                    // Кадр вне отрезка нужен только как опорный.
                    continue;
                }

                // Кадры сверх 30 fps отбрасываются: частота публикации 30 fps (§5.7).
                if (sinceStart % keepEvery != 0)
                {
                    sinceStart++;
                    continue;
                }

                sinceStart++;

                foreach (var image in decoded)
                {
                    // Правка кадра применяется к исходнику до кодирования:
                    // в ленту попадает именно то, что собрал пользователь (ME-01…ME-05).
                    var (frameBgra, frameWidth, frameHeight) =
                        FrameTransform.Apply(image.Bgra, image.Width, image.Height, normalizedFrame);

                    var scaled = Scale(frameBgra, frameWidth, frameHeight, width, height);
                    var encoded = Encode(encoder, width, height, scaled, written == 0);
                    if (encoded.Length == 0)
                    {
                        continue;
                    }

                    writer.WriteVideoFrame(encoded, (int)(frame.TimeMs - startMs), written == 0 || IsKeyFrame(encoded));
                    written++;
                    durationMs = frame.TimeMs - startMs + Math.Max(frame.DurationMs, 1);
                }
            }

            if (written == 0)
            {
                return Failed("Не удалось декодировать ни одного кадра.");
            }

            // 5. Звук: пакеты Opus переносятся как есть, без перекодирования (§5.7).
            var hasAudio = false;
            if (!trim.Muted && timeline.AudioTrack is { } audio && IsOpus(audio.CodecId))
            {
                foreach (var frame in timeline.FramesOf(audio.Number))
                {
                    if (frame.TimeMs < startMs || frame.TimeMs >= endMs)
                    {
                        continue;
                    }

                    var data = Slice(source, frame);
                    if (data.Length == 0)
                    {
                        continue;
                    }

                    writer.WriteAudioPacket(data, (int)(frame.TimeMs - startMs));
                    hasAudio = true;
                }
            }

            var content = writer.ToArray();

            // 6. Результат проверяется до публикации (SC-01).
            var check = MediaValidator.ValidateVideo(content);
            if (!check.Accepted)
            {
                return Failed(check.Error ?? "Результат конвертации не прошёл проверку.");
            }

            watch.Stop();

            return new VideoConversionResult(
                true,
                null,
                content,
                width,
                height,
                durationMs > 0 ? durationMs : endMs - startMs,
                hasAudio)
            {
                ElapsedMs = watch.ElapsedMilliseconds,
                Profile = VideoBudget.NameOf(choice.Size),
                DecodeMsPerFrame = choice.Speed.DecodeMsPerFrame,
                EncodeMsPerMegapixel = choice.Speed.EncodeMsPerMegapixel,
            };
        }
    }

    /// <summary>
    /// Шаг кадров публикации: если исходник быстрее 30 fps, лишние кадры
    /// отбрасываются. Частота исходника берётся из дорожки контейнера, а если
    /// её нет — по меткам времени кадров.
    /// </summary>
    private static int KeepEvery(WebmTrackInfo track, IReadOnlyList<WebmFrame> frames, long startMs, long endMs)
    {
        var fps = track.DefaultDurationNs > 0
            ? 1_000_000_000d / track.DefaultDurationNs
            : MeasuredFps(frames, startMs, endMs);

        if (fps <= TargetFrameRate + FrameRateTolerance)
        {
            return 1;
        }

        return Math.Max(2, (int)Math.Ceiling(fps / TargetFrameRate));
    }

    /// <summary>Частота кадров по меткам времени: медиана шага между кадрами.</summary>
    private static double MeasuredFps(IReadOnlyList<WebmFrame> frames, long startMs, long endMs)
    {
        var deltas = new List<double>();
        var previous = -1L;

        foreach (var frame in frames)
        {
            if (frame.TimeMs < startMs || frame.TimeMs >= endMs)
            {
                continue;
            }

            if (previous >= 0)
            {
                deltas.Add(frame.TimeMs - previous);
            }

            previous = frame.TimeMs;
        }

        if (deltas.Count == 0)
        {
            return TargetFrameRate;
        }

        deltas.Sort();
        var median = deltas[deltas.Count / 2];
        return median > 0 ? 1000d / median : TargetFrameRate;
    }

    /// <summary>
    /// Номер кадра, с которого начинается декодирование: последний опорный
    /// кадр не позже начала отрезка. Без него кадры не восстановятся.
    /// </summary>
    private static int IndexOfKeyFrame(IReadOnlyList<WebmFrame> frames, long startMs)
    {
        var index = 0;

        for (var i = 0; i < frames.Count; i++)
        {
            if (frames[i].TimeMs > startMs)
            {
                break;
            }

            if (frames[i].IsKeyFrame)
            {
                index = i;
            }
        }

        return index;
    }

    /// <summary>
    /// Кодирование кадра в VP9. Первый кадр публикации — опорный: с него
    /// начинается воспроизведение и перемотка (PL-02, PL-03).
    /// </summary>
    private static byte[] Encode(VP9Codec encoder, int width, int height, byte[] bgra, bool forceKeyFrame)
    {
        if (forceKeyFrame)
        {
            encoder.ForceKeyFrame();
        }

        var encoded = encoder.EncodeVideo(width, height, bgra, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP9);
        return encoded ?? [];
    }

    /// <summary>
    /// Опорный ли кадр: в первом байте кадра VP9 лежит несжатая часть
    /// заголовка, бит 2 — тип кадра (0 — опорный, 1 — межкадровый).
    /// </summary>
    private static bool IsKeyFrame(byte[] frame)
        => frame.Length > 0 && (frame[0] & 0xC0) == 0x80 && (frame[0] & 0x04) == 0;

    /// <summary>Битрейт по разрешению: ориентир для VP9 при 30 fps.</summary>
    private static int Bitrate(int width, int height)
        => (int)Math.Clamp(width * (double)height * MediaLimits.MaxVideoFrameRate / 2500d, 400, 8000);

    /// <summary>Размер кадра с учётом предела 1080p (§5.7).</summary>
    /// <summary>Выбор профиля публикации по прогнозу времени конвертации (§10.1, AC-22).</summary>
    private ProfileChoice ChooseProfile(
        WebmTrackInfo video,
        IReadOnlyList<WebmFrame> frames,
        byte[] source,
        long startMs,
        long endMs,
        int keepEvery,
        int frameCount,
        int keyFrameIndex)
    {
        var sourceSize = new VideoSize(video.Width, video.Height);
        var speed = CalibrateSpeed(video, frames, source, startMs, endMs, keepEvery, keyFrameIndex);

        // Калибровка не удалась — профиль не понижается: конвертация идёт как обычно.
        if (speed.DecodeMsPerFrame <= 0 && speed.EncodeMsPerMegapixel <= 0)
        {
            return new ProfileChoice(VideoBudget.Profiles[0], 0, speed);
        }

        var profile = VideoBudget.Choose(
            speed.EncodeMsPerMegapixel,
            sourceSize,
            frameCount,
            _budgetMs,
            speed.DecodeMsPerFrame);
        if (profile is not null)
        {
            return new ProfileChoice(profile, 0, speed);
        }

        // Ни один профиль не укладывается: пользователю предлагается сократить ролик.
        var limit = VideoBudget.MaxDurationSeconds(
            speed.EncodeMsPerMegapixel,
            sourceSize,
            _budgetMs,
            TargetFrameRate,
            speed.DecodeMsPerFrame);
        return new ProfileChoice(null, limit, speed);
    }

    /// <summary>
    /// Измеренная скорость конвертации: декодирование исходника и кодирование результата
    /// считаются отдельно (§10.1, AC-22).
    /// </summary>
    /// <param name="DecodeMsPerFrame">Стоимость декодирования одного кадра исходника, мс.</param>
    /// <param name="EncodeMsPerMegapixel">Стоимость кодирования одного мегапикселя кадра, мс.</param>
    private sealed record SpeedSample(double DecodeMsPerFrame, double EncodeMsPerMegapixel);

    /// <summary>
    /// Калибровка скорости конвертации: отдельно измеряется стоимость декодирования
    /// исходника (она от профиля результата не зависит) и стоимость кодирования
    /// (она падает вместе с числом пикселей). Без такого разделения прогноз
    /// занижает время конвертации и профиль выбирается неверно (§10.1, AC-22).
    /// </summary>
    private SpeedSample CalibrateSpeed(
        WebmTrackInfo video,
        IReadOnlyList<WebmFrame> frames,
        byte[] source,
        long startMs,
        long endMs,
        int keepEvery,
        int keyFrameIndex)
    {
        const int Samples = 6;

        try
        {
            var samples = CollectSamples(frames, source, startMs, endMs, keepEvery, keyFrameIndex, Samples);
            if (samples.Count == 0)
            {
                return new SpeedSample(0, 0);
            }

            // Отдельный декодер: состояние основного не сбивается калибровкой.
            var decoder = new Vp9VideoDecoder();

            // Декодирование: та же работа, что и при конвертации.
            var decodeWatch = Stopwatch.StartNew();
            var decoded = 0;

            foreach (var data in samples)
            {
                if (decoder.Decode(data, video.Width, video.Height).Count > 0)
                {
                    decoded++;
                }
            }

            decodeWatch.Stop();

            // Кодирование: кадры кодируются в 1080p, стоимость переносится на другие
            // профили по числу пикселей.
            var (width, height) = Fit(video.Width, video.Height, VideoBudget.Profiles[0]);
            using var encoder = new VP9Codec(Bitrate(width, height), 8, KeyFrameInterval, 0)
            {
                FrameRate = TargetFrameRate,
            };

            var encodeWatch = Stopwatch.StartNew();
            var encoded = 0;

            foreach (var data in samples)
            {
                foreach (var image in decoder.Decode(data, video.Width, video.Height))
                {
                    var scaled = Scale(image.Bgra, image.Width, image.Height, width, height);
                    if (Encode(encoder, width, height, scaled, encoded == 0).Length == 0)
                    {
                        continue;
                    }

                    encoded++;
                }
            }

            encodeWatch.Stop();

            if (decoded == 0 || encoded == 0)
            {
                return new SpeedSample(0, 0);
            }

            var decodePerFrame = decodeWatch.Elapsed.TotalMilliseconds / decoded;
            var encodePerFrame = encodeWatch.Elapsed.TotalMilliseconds / encoded;

            return new SpeedSample(
                decodePerFrame,
                VideoBudget.MillisecondsPerMegapixel(encodePerFrame, width, height));
        }
        catch (Exception)
        {
            // Калибровка не удалась — профиль не понижается.
            return new SpeedSample(0, 0);
        }
    }

    /// <summary>Кадры для калибровки: несколько кадров ролика подряд.</summary>
    private static List<byte[]> CollectSamples(
        IReadOnlyList<WebmFrame> frames,
        byte[] source,
        long startMs,
        long endMs,
        int keepEvery,
        int keyFrameIndex,
        int limit)
    {
        var samples = new List<byte[]>();
        var sinceStart = 0;

        for (var index = keyFrameIndex; index < frames.Count && samples.Count < limit; index++)
        {
            var frame = frames[index];
            if (frame.TimeMs >= endMs)
            {
                break;
            }

            if (frame.TimeMs < startMs)
            {
                continue;
            }

            if (sinceStart % keepEvery != 0)
            {
                sinceStart++;
                continue;
            }

            sinceStart++;

            var data = Slice(source, frame);
            if (data.Length > 0)
            {
                samples.Add(data);
            }
        }

        return samples;
    }

    /// <summary>Число кадров, которые попадут в результат: по нему считается прогноз.</summary>
    private static int CountFrames(IReadOnlyList<WebmFrame> frames, long startMs, long endMs, int keepEvery)
    {
        var count = 0;
        var sinceStart = 0;

        foreach (var frame in frames)
        {
            if (frame.TimeMs >= endMs)
            {
                break;
            }

            if (frame.TimeMs < startMs)
            {
                continue;
            }

            if (sinceStart % keepEvery == 0)
            {
                count++;
            }

            sinceStart++;
        }

        return count;
    }

    /// <summary>Результат выбора профиля: размер кадра, предельная длительность и измеренная скорость.</summary>
    private sealed record ProfileChoice(VideoSize? Size, int MaxSeconds, SpeedSample Speed);

    private static (int Width, int Height) Fit(int width, int height, VideoSize profile)
    {
        if (width <= 0 || height <= 0)
        {
            return (profile.Width, profile.Height);
        }

        var scale = Math.Min(
            1d,
            Math.Min((double)profile.Width / width, (double)profile.Height / height));

        return (
            Math.Max(2, (int)Math.Round(width * scale / 2) * 2),
            Math.Max(2, (int)Math.Round(height * scale / 2) * 2));
    }

    /// <summary>Кадр кадра: байты блока из файла.</summary>
    private static byte[] Slice(byte[] source, WebmFrame frame)
    {
        var start = (int)frame.Offset;
        var length = (int)frame.Length;

        if (start < 0 || length <= 0 || start + length > source.Length)
        {
            return [];
        }

        return source.AsSpan(start, length).ToArray();
    }

    /// <summary>Масштабирование кадра до профиля публикации.</summary>
    private static byte[] Scale(byte[] bgra, int width, int height, int targetWidth, int targetHeight)
    {
        if (width == targetWidth && height == targetHeight && bgra.Length == width * height * 4)
        {
            return bgra;
        }

        using var source = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(bgra, 0, source.GetPixels(), Math.Min(bgra.Length, width * height * 4));

        using var resized = source.Resize(
            new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul),
            new SKSamplingOptions(SKFilterMode.Linear));

        return resized.Bytes;
    }

    /// <summary>Аудиодорожка Opus: только она переносится в публикацию (§5.7).</summary>
    private static bool IsOpus(string codecId)
        => codecId.Contains("opus", StringComparison.OrdinalIgnoreCase);

    private static VideoConversionResult Failed(string error, SpeedSample? speed = null)
        => new(false, error, null, 0, 0, 0, false)
        {
            DecodeMsPerFrame = speed?.DecodeMsPerFrame ?? 0,
            EncodeMsPerMegapixel = speed?.EncodeMsPerMegapixel ?? 0,
        };

    /// <summary>
    /// Кодировщик живёт только внутри конверсии, освобождать нечего:
    /// состояние потока между файлами переносить нельзя.
    /// </summary>
    public void Dispose()
    {
    }
}
