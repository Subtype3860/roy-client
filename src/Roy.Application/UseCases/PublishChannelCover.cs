using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Identity;
using Roy.Core.Limits;
using Roy.Core.Media;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Обложка канала (§5.11, экран 06): отдельное подписанное событие channel.cover
/// с описанием раздачи файла. Сам файл передаётся только по P2P, как и любое
/// другое медиа (§5.7).
/// </summary>
public sealed class PublishChannelCover
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;
    private readonly IMediaPipeline _pipeline;
    private readonly MediaExchange? _exchange;

    public PublishChannelCover(
        ILocalStore store,
        IIdentityVault vault,
        IEd25519Signer signer,
        IClock clock,
        IMediaPipeline pipeline,
        MediaExchange? exchange = null)
    {
        _store = store;
        _vault = vault;
        _signer = signer;
        _clock = clock;
        _pipeline = pipeline;
        _exchange = exchange;
    }

    /// <summary>Публикует обложку личного канала: конвертация, описание раздачи и событие.</summary>
    public async Task<PublishMediaResult> RunAsync(
        byte[] image,
        CancellationToken cancellationToken = default,
        int pieceLength = MediaLimits.DefaultPieceLength)
    {
        if (image.Length == 0)
        {
            return new PublishMediaResult(false, "Файл обложки пуст.");
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var manifest = await _store.LoadManifestAsync(identity.ChannelId, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            return new PublishMediaResult(false, "Личный канал не создан: сначала создайте личность устройства (ID-01).");
        }

        var converted = _pipeline.ConvertPhoto(image);
        if (converted is null)
        {
            return new PublishMediaResult(false, "Файл обложки не декодируется как изображение.");
        }

        var metainfo = MediaShareDescription.Describe(converted.Photo, "cover.webp", pieceLength);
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
            null,
            null);

        var evt = new ChannelEvent
        {
            Type = EventTypes.ChannelCover,
            Channel = identity.ChannelId,
            Author = identity.Fingerprint,
            Epoch = manifest.Epoch,
            Lamport = await _store.NextLamportAsync(identity.ChannelId, cancellationToken).ConfigureAwait(false),
            // Число голов ограничено лимитом parents[] (§4.4).
            Parents = ChannelParents.Limit(
                await _store.LoadChannelHeadsAsync(identity.ChannelId, cancellationToken).ConfigureAwait(false)),
            CreatedAt = _clock.UtcNow,
            Body = new JsonObject
            {
                ["media"] = new JsonArray(attachment.ToJson()),
            },
        };

        var signed = EventSigning.Sign(
            evt,
            _signer,
            identity.Keys.Ed25519SecretKey,
            identity.Keys.Ed25519PublicKey);

        if (signed.SignedBytes.Length > ProtocolLimits.MaxSignedEventBytes)
        {
            return new PublishMediaResult(false, "Событие превышает лимит 512 КБ (§4.4).");
        }

        await _store.SaveEventAsync(signed, _clock.MonotonicUtcNow, cancellationToken).ConfigureAwait(false);
        await _store.SaveChannelCoverAsync(
            identity.ChannelId,
            signed.Id,
            attachment.ToJson().ToJsonString(),
            cancellationToken).ConfigureAwait(false);

        // Файл обложки раздаётся по P2P: куски у пиров, в событии — описание раздачи.
        if (_exchange is not null)
        {
            await _exchange.ShareAsync(
                identity.ChannelId,
                metainfo.Infohash,
                converted.Photo,
                (int)metainfo.PieceLength,
                cancellationToken,
                MediaKind.Photo).ConfigureAwait(false);
        }

        return new PublishMediaResult(true, null, signed, [attachment]);
    }
}
