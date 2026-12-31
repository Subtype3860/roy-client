using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Roy.Platform.Abstractions;

// WasapiCapture помечен устаревшим в NAudio 3.x: новый WasapiRecorder отдаёт звук
// асинхронным потоком и переходит на этап платформенных модулей захвата.
// Здесь нужен простой буфер с обратным вызовом, поэтому используется прежний класс.
#pragma warning disable CS0618

namespace Roy.Platform.Desktop;

/// <summary>
/// Захват микрофона на Windows: WASAPI (NAudio) с приведением к профилю звонка —
/// 48 кГц, 16 бит, стерео (§5.10). Доступ к микрофону берётся только на время звонка.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DesktopMicrophoneCapture : IMicrophoneCapture, IDisposable
{
    private const int TargetSampleRate = 48_000;
    private const int TargetChannels = 2;

    private readonly List<byte> _buffer = [];
    private readonly object _gate = new();

    private WasapiCapture? _capture;
    private WaveFormat? _format;

    public bool IsAvailable { get; private set; }

    /// <summary>Имя устройства захвата: пусто, пока захват не запущен.</summary>
    public string DeviceName { get; private set; } = string.Empty;

    /// <summary>Есть ли устройство захвата на этом компьютере: проверка до звонка.</summary>
    public static bool ProbeDevice()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var probe = new WasapiCapture();
            return probe.WaveFormat is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool Start()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        lock (_gate)
        {
            if (_capture is not null)
            {
                return true;
            }

            try
            {
                var capture = new WasapiCapture();

                // Профиль звонка: 48 кГц, 16 бит, стерео. Если устройство не поддерживает
                // такой формат, остаётся формат устройства — тогда звук приводится вручную.
                try
                {
                    capture.WaveFormat = new WaveFormat(TargetSampleRate, 16, TargetChannels);
                }
                catch (Exception)
                {
                }

                capture.DataAvailable += OnDataAvailable;
                capture.StartRecording();

                _capture = capture;
                _format = capture.WaveFormat;
                IsAvailable = true;

                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    using var endpoint = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                    DeviceName = endpoint.FriendlyName;
                }
                catch (Exception)
                {
                    DeviceName = "Микрофон (имя устройства недоступно)";
                }

                return true;
            }
            catch (Exception)
            {
                IsAvailable = false;
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_capture is null)
            {
                return;
            }

            try
            {
                _capture.DataAvailable -= OnDataAvailable;
                _capture.StopRecording();
                _capture.Dispose();
            }
            catch (Exception)
            {
            }

            _capture = null;
            _buffer.Clear();
        }
    }

    public bool TryRead(out short[] pcm)
    {
        pcm = [];

        lock (_gate)
        {
            if (_capture is null || _format is null || _buffer.Count == 0)
            {
                return false;
            }

            // Забирается 20 мс звука: такт отправки пакета Opus.
            var wanted = _format.AverageBytesPerSecond / 50;
            if (_buffer.Count < wanted)
            {
                return false;
            }

            var chunk = _buffer.GetRange(0, wanted).ToArray();
            _buffer.RemoveRange(0, wanted);

            pcm = Convert(chunk, _format);
        }

        return pcm.Length > 0;
    }

    public void Dispose() => Stop();

    private void OnDataAvailable(object? sender, WaveInEventArgs args)
    {
        lock (_gate)
        {
            // Буфер ограничен: старые отсчёты не нужны, если потребитель отстаёт.
            if (_buffer.Count > 48_000 * 4 * 4)
            {
                _buffer.RemoveRange(0, _buffer.Count - (48_000 * 4));
            }

            _buffer.AddRange(args.Buffer);
        }
    }

    /// <summary>
    /// Приводит звук устройства к профилю звонка: 16 бит, 48 кГц, стерео.
    /// Пересэмплирование — линейное, моно разворачивается в два канала.
    /// </summary>
    private static short[] Convert(byte[] buffer, WaveFormat format)
    {
        var samples = ReadSamples(buffer, format);
        if (samples.Length == 0)
        {
            return [];
        }

        var channels = Math.Max(1, format.Channels);
        var frames = samples.Length / channels;

        // Пересэмплирование по частоте устройства.
        if (format.SampleRate != TargetSampleRate && frames > 0)
        {
            var targetFrames = (int)Math.Round(frames * (double)TargetSampleRate / format.SampleRate);
            var resampled = new short[targetFrames * TargetChannels];

            for (var i = 0; i < targetFrames; i++)
            {
                var position = i * (double)format.SampleRate / TargetSampleRate;
                var index = (int)position;
                var frac = position - index;

                if (index >= frames - 1)
                {
                    for (var c = 0; c < TargetChannels; c++)
                    {
                        var last = samples[((frames - 1) * channels) + Math.Min(c, channels - 1)];
                        resampled[(i * TargetChannels) + c] = last;
                    }

                    continue;
                }

                for (var c = 0; c < TargetChannels; c++)
                {
                    var a = samples[(index * channels) + Math.Min(c, channels - 1)];
                    var b = samples[(((index + 1) * channels) + Math.Min(c, channels - 1))];
                    resampled[(i * TargetChannels) + c] = (short)(a + ((b - a) * frac));
                }
            }

            samples = resampled;
        }
        else if (channels == 1)
        {
            var stereo = new short[samples.Length * 2];
            for (var i = 0; i < samples.Length; i++)
            {
                stereo[i * 2] = samples[i];
                stereo[(i * 2) + 1] = samples[i];
            }

            samples = stereo;
        }

        return samples;
    }

    /// <summary>Читает отсчёты из буфера: PCM 16 бит или IEEE float 32.</summary>
    private static short[] ReadSamples(byte[] buffer, WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            var count = buffer.Length / 4;
            var result = new short[count];

            for (var i = 0; i < count; i++)
            {
                var value = BitConverter.ToSingle(buffer, i * 4);
                result[i] = (short)Math.Clamp(value * short.MaxValue, short.MinValue, short.MaxValue);
            }

            return result;
        }

        if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16)
        {
            var count = buffer.Length / 2;
            var result = new short[count];

            for (var i = 0; i < count; i++)
            {
                result[i] = BitConverter.ToInt16(buffer, i * 2);
            }

            return result;
        }

        return [];
    }
}
