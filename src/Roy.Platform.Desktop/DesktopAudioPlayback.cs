using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Roy.Platform.Abstractions;

namespace Roy.Platform.Desktop;

/// <summary>
/// Воспроизведение звука собеседника на Windows: WASAPI (NAudio).
/// Звук выводится только во время звонка, устройство освобождается при завершении (CA-08).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DesktopAudioPlayback : IAudioPlayback, IDisposable
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int LatencyMs = 200;

    private readonly object _gate = new();

    private WasapiPlayer? _output;
    private BufferedWaveProvider? _provider;
    private bool _muted;

    public bool IsAvailable { get; private set; }

    /// <summary>Имя устройства вывода: пусто, пока вывод не запущен.</summary>
    public string DeviceName { get; private set; } = string.Empty;

    /// <summary>Есть ли устройство вывода на этом компьютере: проверка до звонка.</summary>
    public static bool ProbeDevice()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var probe = new WasapiPlayerBuilder()
                .WithSharedMode()
                .WithLatency(LatencyMs)
                .Build();

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool Start()
    {
        lock (_gate)
        {
            if (_output is not null)
            {
                return true;
            }

            try
            {
                _provider = new BufferedWaveProvider(new WaveFormat(SampleRate, 16, Channels))
                {
                    DiscardOnBufferOverflow = true,
                };

                _output = new WasapiPlayerBuilder()
                    .WithSharedMode()
                    .WithLatency(LatencyMs)
                    .Build();
                _output.Init(_provider);
                _output.Play();

                IsAvailable = true;

                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    using var endpoint = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
                    DeviceName = endpoint.FriendlyName;
                }
                catch (Exception)
                {
                    DeviceName = "Динамики (имя устройства недоступно)";
                }

                return true;
            }
            catch (Exception)
            {
                // Устройства вывода может не быть: звонок продолжается без звука.
                IsAvailable = false;
                _output = null;
                _provider = null;
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_output is null)
            {
                return;
            }

            try
            {
                _output.Stop();
                _output.Dispose();
            }
            catch (Exception)
            {
            }

            _output = null;
            _provider = null;
        }
    }

    public void Play(short[] pcm)
    {
        if (pcm.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_provider is null || _muted)
            {
                return;
            }

            var bytes = new byte[pcm.Length * 2];
            Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);

            try
            {
                _provider.AddSamples(bytes, 0, bytes.Length);
            }
            catch (Exception)
            {
                // Переполнение буфера вывода не должно прерывать звонок.
                try
                {
                    _provider.ClearBuffer();
                }
                catch (Exception)
                {
                }
            }
        }
    }

    public void SetMuted(bool muted)
    {
        lock (_gate)
        {
            _muted = muted;
        }
    }

    public void Dispose() => Stop();
}
