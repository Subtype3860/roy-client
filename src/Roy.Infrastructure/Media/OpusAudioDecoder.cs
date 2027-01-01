using Concentus;
using Roy.Application.Abstractions;

namespace Roy.Infrastructure.Media;

/// <summary>
/// Встроенный декодер Opus (PL-03): Concentus, чистый .NET без нативных библиотек.
/// Длительность пакета берётся из его первого байта: 10, 20, 40 или 60 мс.
/// </summary>
public sealed class OpusAudioDecoder : IAudioPacketDecoder
{
    private readonly object _gate = new();

    private IOpusDecoder? _decoder;
    private int _sampleRate;
    private int _channels;

    public short[] Decode(byte[] packet, int sampleRate, int channels)
    {
        if (packet is null || packet.Length == 0 || sampleRate <= 0 || channels <= 0)
        {
            return [];
        }

        lock (_gate)
        {
            if (_decoder is null || _sampleRate != sampleRate || _channels != channels)
            {
                _decoder?.Dispose();
                _decoder = OpusCodecFactory.CreateDecoder(sampleRate, channels);
                _sampleRate = sampleRate;
                _channels = channels;
            }

            var samplesPerChannel = sampleRate * FrameSizeMs(packet[0]) / 1000;
            if (samplesPerChannel <= 0)
            {
                return [];
            }

            var pcm = new short[samplesPerChannel * channels];
            _decoder.Decode(packet, pcm, pcm.Length);
            return pcm;
        }
    }

    /// <summary>Длительность пакета по коду оглавления Opus (RFC 6716).</summary>
    private static int FrameSizeMs(byte toc)
    {
        var config = (toc >> 3) & 0x03;
        return config switch
        {
            0 => 10,
            1 => 20,
            2 => 40,
            _ => 60,
        };
    }
}
