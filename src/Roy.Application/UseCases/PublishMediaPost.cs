using System.Diagnostics;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Identity;
using Roy.Core.Limits;
using Roy.Core.Media;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Публикация новости с фото (CO-01, §5.7–§5.8): проверка исходника, конвертация в WebP,
/// структурная проверка результата, вычисление SHA-256 и торрента v2, подписанное событие.
/// Медиа раздаётся только по P2P: в событие попадает превью и описание раздачи, не сам файл.
/// </summary>
public sealed class PublishMediaPost
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;
    private readonly IMediaPipeline _pipeline;
    private readonly MediaExchange? _exchange;
    private readonly IPhotoEditor? _editor;
    private readonly IVideoPipeline? _video;

    public PublishMediaPost(
        ILocalStore store,
        IIdentityVault vault,
        IEd25519Signer signer,
        IClock clock,
        IMediaPipeline pipeline,
        MediaExchange? exchange = null,
        IPhotoEditor? editor = null,
        IVideoPipeline? video = null)
    {
        _store = store;
        _vault = vault;
        _signer = signer;
        _clock = clock;
        _pipeline = pipeline;
        _exchange = exchange;
        _editor = editor;
        _video = video;
    }

    public Task<PublishMediaResult> RunAsync(
        string text,
        IReadOnlyList<byte[]> photos,
        CancellationToken cancellationToken = default,
        int pieceLength = MediaLimits.DefaultPieceLength)
        => RunAsync(text, photos.Select(photo => new MediaSource(photo)).ToArray(), true, cancellationToken, pieceLength);

    /// <summary>Публикация новости с фото и закрытыми комментариями (CM-03).</summary>
    public Task<PublishMediaResult> RunAsync(
        string text,
        IReadOnlyList<byte[]> photos,
        bool allowComments,
        CancellationToken cancellationToken = default,
        int pieceLength = MediaLimits.DefaultPieceLength)
        => RunAsync(text, photos.Select(photo => new MediaSource(photo)).ToArray(), allowComments, cancellationToken, pieceLength);

    /// <summary>
    /// Публикация новости с фото и правками кадра (§5.8, ME-01…ME-05):
    /// правка применяется к исходнику до конвертации, поэтому в ленту попадает
    /// именно то изображение, которое собрал пользователь.
    /// </summary>
    public Task<PublishMediaResult> RunAsync(
        string text,
        IReadOnlyList<MediaSource> sources,
        CancellationToken cancellationToken = default,
        int pieceLength = MediaLimits.DefaultPieceLength)
        => RunAsync(text, sources, true, cancellationToken, pieceLength);

    /// <summary>
    /// Публикация новости с фото, правками кадра и закрытыми комментариями (CM-03).
    /// </summary>
    public async Task<PublishMediaResult> RunAsync(
        string text,
        IReadOnlyList<MediaSource> sources,
        bool allowComments,
        CancellationToken cancellationToken = default,
        int pieceLength = MediaLimits.DefaultPieceLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new PublishMediaResult(false, "Пустая публикация недопустима (CO-01).");
        }

        if (text.Length > ProtocolLimits.MaxPostTextChars)
        {
            return new PublishMediaResult(false, $"Текст длиннее {ProtocolLimits.MaxPostTextChars} символов (§4.4).");
        }

        // В посте не больше пяти фото и одного видео (§4.4, ME-01).
        var photos = sources.Count(source => source.Video is null);
        if (photos > ProtocolLimits.MaxPhotosPerPost)
        {
            return new PublishMediaResult(false, $"Не больше {ProtocolLimits.MaxPhotosPerPost} фото в посте (§4.4).");
        }

        var videos = sources.Count(source => source.Video is not null);
        if (videos > ProtocolLimits.MaxVideosPerPost)
        {
            return new PublishMediaResult(false, $"Не больше {ProtocolLimits.MaxVideosPerPost} видео в посте (§4.4).");
        }

        // Личный канал и манифест нужны для подписи события: без них публикация невозможна.
        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var manifest = await _store.LoadManifestAsync(identity.ChannelId, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            return new PublishMediaResult(false, "Личный канал не создан: сначала создайте личность устройства (ID-01).");
        }

        var attachments = new List<MediaAttachment>();
        var files = new List<(MediaAttachment Attachment, byte[] Content)>();

        // Профиль и время конвертации показываются пользователю (§10.1, AC-22).
        string? videoProfile = null;
        long videoElapsedMs = 0;
        var watch = Stopwatch.StartNew();

        for (var index = 0; index < sources.Count; index++)
        {
            // Правка кадра применяется к исходнику до конвертации (ME-01…ME-05).
            var source = sources[index].Content;
            var edit = sources[index].Edit;

            // Видео: свой конвейер (§5.7, MD-02, MD-15) — WebM, VP9 и Opus.
            if (sources[index].Video is not null)
            {
                if (_video is null)
                {
                    return new PublishMediaResult(false, "Публикация видео на этой платформе пока не подключена.");
                }

                // Правка кадра (кадрирование и поворот) применяется к видео так же,
                // как к фотографии: пользователь собирает кадр один раз (ME-01…ME-05).
                var convertedVideo = _video.ConvertVideo(source, sources[index].Video, edit);
                if (!convertedVideo.Converted || convertedVideo.Content is null)
                {
                    return new PublishMediaResult(
                        false,
                        $"Видео не опубликовано: {convertedVideo.Error ?? "конвертация не удалась"}");
                }

                var videoMetainfo = DescribeShare(convertedVideo.Content, "video-1.webm", pieceLength);
                var videoAttachment = new MediaAttachment(
                    Guid.NewGuid().ToString("N"),
                    MediaKinds.Video,
                    MediaLimits.MimeWebM,
                    convertedVideo.Width,
                    convertedVideo.Height,
                    convertedVideo.DurationMs,
                    convertedVideo.Content.LongLength,
                    MediaCodecs.VideoVp9,
                    convertedVideo.HasAudio ? MediaCodecs.AudioOpus : null,
                    videoMetainfo,
                    Hashing.Sha256Hex(convertedVideo.Content),
                    null,
                    null);

                videoProfile = convertedVideo.Profile;
                videoElapsedMs = convertedVideo.ElapsedMs;

                attachments.Add(videoAttachment);
                files.Add((videoAttachment, convertedVideo.Content));
                continue;
            }

            if (_editor is not null && !edit.IsEmpty)
            {
                var edited = _editor.Apply(source, edit);
                if (edited is null)
                {
                    return new PublishMediaResult(false, $"Файл {index + 1} не декодируется как изображение.");
                }

                source = edited;
            }

            var converted = _pipeline.ConvertPhoto(source);
            if (converted is null)
            {
                return new PublishMediaResult(false, $"Файл {index + 1} не декодируется как изображение.");
            }

            // Результат конвертации проверяется до публикации (§5.8, шаг 5).
            var validation = MediaValidator.ValidatePhoto(converted.Photo);
            if (!validation.Accepted)
            {
                return new PublishMediaResult(false, $"Файл {index + 1} отклонён валидацией: {validation.Error}");
            }

            if (validation.NotesList.Count > 0)
            {
                return new PublishMediaResult(
                    false,
                    $"Файл {index + 1} содержит метаданные ({string.Join(", ", validation.NotesList)}), они должны быть удалены.");
            }

            var metainfo = DescribeShare(converted.Photo, $"photo-{index + 1}.webp", pieceLength);

            var preview = converted.Preview.Length > 0 ? Convert.ToBase64String(converted.Preview) : null;
            if (preview is not null)
            {
                var previewValidation = MediaValidator.ValidatePhoto(converted.Preview);
                if (!previewValidation.Accepted || previewValidation.NotesList.Count > 0)
                {
                    preview = null;
                }
            }

            var attachment = new MediaAttachment(
                Guid.NewGuid().ToString("N"),
                MediaKinds.Photo,
                MediaLimits.MimeWebP,
                converted.Width,
                converted.Height,
                0,
                converted.Photo.LongLength,
                null,
                null,
                metainfo,
                converted.Sha256,
                converted.PreviewSha256,
                preview);

            attachments.Add(attachment);
            files.Add((attachment, converted.Photo));
        }

        var signed = await BuildEventAsync(identity, manifest, text, attachments, allowComments, includePreviews: true, cancellationToken)
            .ConfigureAwait(false);

        if (signed is null)
        {
            // Превью не влезают в событие: публикуется описание раздачи без превью (§4.4).
            signed = await BuildEventAsync(identity, manifest, text, attachments, allowComments, includePreviews: false, cancellationToken)
                .ConfigureAwait(false);
        }

        if (signed is null)
        {
            return new PublishMediaResult(false, "Событие превышает лимит 512 КБ (§4.4).");
        }

        await _store.SaveEventAsync(signed, _clock.MonotonicUtcNow, cancellationToken).ConfigureAwait(false);

        // Файл раздаётся по P2P: куски у пиров, а в подписанном событии — описание раздачи.
        await ShareAsync(files, cancellationToken).ConfigureAwait(false);

        watch.Stop();

        return new PublishMediaResult(true, null, signed, attachments)
        {
            VideoProfile = videoProfile,
            VideoElapsedMs = videoElapsedMs,
            ElapsedMs = watch.ElapsedMilliseconds,
        };
    }

    /// <summary>
    /// Объявление раздачи для опубликованных файлов: куски раскладываются и
    /// сохраняются в кэш, пиры узнают о раздаче (§5.7, §8.5).
    /// </summary>
    private async Task ShareAsync(
        IReadOnlyList<(MediaAttachment Attachment, byte[] Content)> files,
        CancellationToken cancellationToken)
    {
        if (_exchange is null || files.Count == 0)
        {
            return;
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        foreach (var (attachment, content) in files)
        {
            var metainfo = attachment.Metainfo;
            if (metainfo is null || string.IsNullOrEmpty(metainfo.Infohash))
            {
                continue;
            }

            // Видео и фото различаются в учёте: видео вытесняется раньше (MD-05).
            var kind = string.Equals(attachment.Kind, MediaKinds.Video, StringComparison.Ordinal)
                ? MediaKind.Video
                : MediaKind.Photo;

            await _exchange.ShareAsync(
                identity.ChannelId,
                metainfo.Infohash,
                content,
                (int)metainfo.PieceLength,
                cancellationToken,
                kind).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Описание раздачи для готового WebP: инфохэш, длина куска и корневые хеши (BEP 52).
    /// Считается тем же кодом, что и при публикации, — расхождение невозможно.
    /// </summary>
    public TorrentMetainfo DescribeShare(
        byte[] photo,
        string name = "photo-1.webp",
        int pieceLength = MediaLimits.DefaultPieceLength)
        => MediaShareDescription.Describe(photo, name, pieceLength);

    private async Task<SignedEvent?> BuildEventAsync(
        Identity identity,
        ChannelManifest manifest,
        string text,
        IReadOnlyList<MediaAttachment> attachments,
        bool allowComments,
        bool includePreviews,
        CancellationToken cancellationToken)
    {
        var media = new JsonArray();
        foreach (var attachment in attachments)
        {
            var json = attachment.ToJson();
            if (!includePreviews && json.ContainsKey("preview"))
            {
                json.Remove("preview");
            }

            media.Add(json);
        }

        var evt = new ChannelEvent
        {
            Type = EventTypes.PostCreate,
            Channel = identity.ChannelId,
            Author = identity.Fingerprint,
            Epoch = manifest.Epoch,
            Lamport = await _store.NextLamportAsync(identity.ChannelId, cancellationToken).ConfigureAwait(false),
            // Родители — головы канала: журнал остаётся связным (§5.11).
            // Число голов ограничено лимитом parents[] (§4.4).
            Parents = ChannelParents.Limit(
                await _store.LoadChannelHeadsAsync(identity.ChannelId, cancellationToken).ConfigureAwait(false)),
            CreatedAt = _clock.UtcNow,
            Body = new JsonObject
            {
                ["text"] = text,
                ["allowComments"] = allowComments,
                ["media"] = media,
            },
        };

        var signed = EventSigning.Sign(evt, _signer, identity.Keys.Ed25519SecretKey, identity.Keys.Ed25519PublicKey);
        return signed.SignedBytes.Length > ProtocolLimits.MaxSignedEventBytes ? null : signed;
    }
}

/// <summary>Результат публикации с медиа.</summary>
public sealed record PublishMediaResult(
    bool Published,
    string? Error,
    SignedEvent? Event = null,
    IReadOnlyList<MediaAttachment>? Attachments = null)
{
    /// <summary>Профиль публикации ролика: 1080p, 720p или 480p (§10.1, AC-22).</summary>
    public string? VideoProfile { get; init; }

    /// <summary>Время конвертации ролика, мс (§10.1, AC-22).</summary>
    public long VideoElapsedMs { get; init; }

    /// <summary>
    /// Время публикации целиком, мс: конвертация, раздача и подпись (§10.1).
    /// </summary>
    public long ElapsedMs { get; init; }
}
