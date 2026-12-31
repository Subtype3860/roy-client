using Concentus;
using Concentus.Enums;
using SIPSorceryMedia.Abstractions;

namespace Roy.Infrastructure.Calls;

/// <summary>
/// Кодировщик и декодер Opus для звонка: порт libopus (Concentus, MIT) — без нативных библиотек.
/// Opus — обязательный аудиокодек профиля (§5.10).
/// </summary>
public sealed class OpusAudioEncoder : IAudioEncoder
{
    private const int MaxPacketBytes = 1275;

    private readonly IOpusEncoder _encoder;
    private readonly IOpusDecoder _decoder;
    private readonly int _channels;

    public OpusAudioEncoder(int sampleRate = 48_000, int channels = 2)
    {
        _channels = channels;
        _encoder = OpusCodecFactory.CreateEncoder(sampleRate, channels, OpusApplication.OPUS_APPLICATION_VOIP, null);
        _decoder = OpusCodecFactory.CreateDecoder(sampleRate, channels, null);
    }

    /// <summary>Форматы, которые поддерживает кодировщик.</summary>
    public List<AudioFormat> SupportedFormats { get; } =
    [
        new AudioFormat(AudioCodecsEnum.OPUS, 111, 48_000, 2, "minptime=10;useinbandfec=1"),
    ];

    /// <summary>Кодирует PCM в пакет Opus.</summary>
    public byte[] EncodeAudio(short[] pcm, AudioFormat format)
    {
        var frameSize = pcm.Length / _channels;
        if (frameSize <= 0)
        {
            return [];
        }

        var buffer = new byte[MaxPacketBytes];
        var length = _encoder.Encode(pcm.AsSpan(), frameSize, buffer.AsSpan(), buffer.Length);
        return length <= 0 ? [] : buffer[..length];
    }

    /// <summary>Декодирует пакет Opus в PCM.</summary>
    public short[] DecodeAudio(byte[] encodedSample, AudioFormat format)
    {
        var pcm = new short[5760];
        var samples = _decoder.Decode(encodedSample.AsSpan(), pcm.AsSpan(), 2880, false);
        return samples <= 0 ? [] : pcm[..(samples * _channels)];
    }
}
