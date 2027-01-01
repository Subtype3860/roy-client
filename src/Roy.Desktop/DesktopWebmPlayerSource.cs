using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Infrastructure.Media;
using Roy.Platform.Abstractions;
using Roy.Ui.ViewModels;

namespace Roy.Desktop;

/// <summary>
/// Плеер для настольной головы: файл берётся из локального кэша раздачи P2P,
/// декодирование — встроенное (VP9 и Opus), звук выводится на устройство.
/// </summary>
internal sealed class DesktopWebmPlayerSource : IWebmPlayerSource
{
    private readonly IMediaCache _cache;
    private readonly IVideoFrameDecoder _videoDecoder;
    private readonly IAudioPacketDecoder _audioDecoder;
    private readonly IAudioPlayback? _audio;
    private readonly IClock _clock;

    public DesktopWebmPlayerSource(
        IMediaCache cache,
        IVideoFrameDecoder videoDecoder,
        IAudioPacketDecoder audioDecoder,
        IAudioPlayback? audio,
        IClock clock)
    {
        _cache = cache;
        _videoDecoder = videoDecoder;
        _audioDecoder = audioDecoder;
        _audio = audio;
        _clock = clock;
    }

    public WebmPlayerViewModel Create(MediaAttachment attachment)
    {
        var player = new WebmPlayer(_videoDecoder, _clock, _audioDecoder, _audio);
        return new WebmPlayerViewModel(player, () => Open(attachment), verified: true, title: attachment.Id);
    }

    /// <summary>
    /// Открывает собранный файл из кэша. В кэш попадают только проверенные
    /// файлы, поэтому встроенный плеер открывает только их (PL-04).
    /// </summary>
    private IMediaPlaybackSource? Open(MediaAttachment attachment)
    {
        foreach (var mediaId in Candidates(attachment))
        {
            var path = _cache.FilePath(mediaId);
            if (path is not null)
            {
                return new FileMediaPlaybackSource(path, attachment.Size);
            }
        }

        return null;
    }

    /// <summary>Ключ медиа в кэше: инфохэш раздачи, иначе идентификатор вложения.</summary>
    private static IEnumerable<string> Candidates(MediaAttachment attachment)
    {
        if (attachment.Metainfo is not null && !string.IsNullOrEmpty(attachment.Metainfo.Infohash))
        {
            yield return attachment.Metainfo.Infohash;
        }

        yield return attachment.Id;
    }
}
