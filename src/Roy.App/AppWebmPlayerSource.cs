using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Infrastructure.Media;
using Roy.Platform.Abstractions;
using Roy.Ui.ViewModels;

namespace Roy.App;

/// <summary>
/// Плеер ленты для любой головы: файл берётся из локального кэша раздачи P2P,
/// декодирование — встроенное (VP9 и Opus), звук выводится на устройство.
/// </summary>
public sealed class AppWebmPlayerSource : IWebmPlayerSource
{
    private readonly IMediaCache _cache;
    private readonly IVideoFrameDecoder _videoDecoder;
    private readonly IAudioPacketDecoder _audioDecoder;
    private readonly IAudioPlayback? _audio;
    private readonly IClock _clock;
    private readonly MediaExchange? _exchange;

    public AppWebmPlayerSource(
        IMediaCache cache,
        IVideoFrameDecoder videoDecoder,
        IAudioPacketDecoder audioDecoder,
        IAudioPlayback? audio,
        IClock clock,
        MediaExchange? exchange = null)
    {
        _cache = cache;
        _videoDecoder = videoDecoder;
        _audioDecoder = audioDecoder;
        _audio = audio;
        _clock = clock;
        _exchange = exchange;
    }

    public WebmPlayerViewModel Create(MediaAttachment attachment, string channelId)
    {
        var player = new WebmPlayer(_videoDecoder, _clock, _audioDecoder, _audio);
        return new WebmPlayerViewModel(player, () => Open(attachment, channelId), verified: true, title: attachment.Id);
    }

    /// <summary>
    /// Открывает собранный файл из кэша. В кэш попадают только проверенные
    /// файлы, поэтому встроенный плеер открывает только их (PL-04).
    /// </summary>
    private IMediaPlaybackSource? Open(MediaAttachment attachment, string channelId)
    {
        foreach (var mediaId in Candidates(attachment))
        {
            var path = _cache.FilePath(mediaId);
            if (path is not null)
            {
                return new FileMediaPlaybackSource(path, attachment.Size);
            }
        }

        // Файла ещё нет: запрашиваем его у пиров по описанию раздачи из поста (MD-03).
        RequestAsync(channelId, attachment);
        return null;
    }

    /// <summary>
    /// Запрос файла по P2P: он придёт по топику раздачи, а плеер откроет его,
    /// когда файл собран и проверен. Переключатель «Скачивать автоматически»
    /// здесь не действует: пользователь сам открыл видео (MD-06).
    /// </summary>
    private void RequestAsync(string channelId, MediaAttachment attachment)
    {
        if (_exchange is null)
        {
            return;
        }

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await _exchange.FetchAttachmentAsync(channelId, attachment).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Ошибка сети не должна ронять интерфейс: файл докачается позже.
                }
            },
            CancellationToken.None);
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
