using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Media;

namespace Roy.Application.UseCases;

/// <summary>
/// Раздача медиаобъектов по P2P (PoC этапа 0, §5.7, §8.5): отправитель раскладывает файл на куски
/// и объявляет раздачу, получатель запрашивает недостающие куски у пиров, проверяет хеш каждого
/// куска и общий SHA-256 и только потом собирает файл. Файл, не прошедший проверку, не показывается
/// и не сидируется (§5.8).
/// </summary>
public sealed class MediaExchange
{
    private readonly IMediaCache _cache;
    private readonly INetworkSyncTransport _network;
    private readonly MediaPolicyEngine? _policy;

    public MediaExchange(IMediaCache cache, INetworkSyncTransport network, MediaPolicyEngine? policy = null)
    {
        _cache = cache;
        _network = network;
        _policy = policy;
    }

    public bool IsAvailable => _network.IsAvailable;

    /// <summary>
    /// Причина приостановки передач по условиям сети и питания (MD-06);
    /// null — передачи разрешены. Причина показывается пользователю, а не
    /// остаётся молчаливым отказом (ST-03).
    /// </summary>
    public async Task<string?> GetBlockReasonAsync(CancellationToken cancellationToken = default)
        => _policy is null
            ? null
            : await _policy.GetTransferBlockReasonAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Отправитель: сохраняет куски в локальный кэш и объявляет раздачу в сети.
    /// </summary>
    public async Task<MediaOffer> ShareAsync(
        string channelId,
        string mediaId,
        byte[] content,
        int pieceLength,
        CancellationToken cancellationToken = default,
        MediaKind kind = MediaKind.Photo)
    {
        MediaPieceHasher.ValidatePieceLength(pieceLength);

        // Место под файл освобождается до раскладки: квота хранилища соблюдается (MD-05).
        if (_policy is not null)
        {
            await _policy.ApplyQuotaAsync(content.LongLength, cancellationToken).ConfigureAwait(false);
        }

        // Файл режется на куски по piece length; их целостность проверяется по слою из медиаинфо.
        var pieceCount = content.Length == 0 ? 0 : (content.Length + pieceLength - 1) / pieceLength;
        for (var index = 0; index < pieceCount; index++)
        {
            _cache.SavePiece(mediaId, index, Slice(content, index, pieceLength));
        }

        var offer = new MediaOffer(
            mediaId,
            string.Empty,
            Hash(content),
            content.LongLength,
            pieceLength,
            pieceCount);

        // Учёт записи: вид, объём и прогресс — для «Хранилища» и порядка вытеснения (MD-11).
        _cache.Track(mediaId, kind, content.LongLength, content.LongLength, channelId);

        // Собранный файл кладётся в кэш целиком: свой пост автор смотрит сразу,
        // а встроенный плеер открывает только файлы кэша (PL-01, PL-04).
        _cache.SaveFile(mediaId, content);

        // Раздача объявляется в сеть, только когда передачи разрешены (MD-06):
        // при тарифицируемой сети или питании от батареи файл лежит в кэше,
        // но пиры о нём не узнают.
        if (await GetBlockReasonAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            await _network.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Media, channelId, BuildOffer(offer)),
                cancellationToken).ConfigureAwait(false);
        }

        return offer;
    }

    /// <summary>
    /// Получатель: запрашивает недостающие куски, проверяет их и собирает файл.
    /// </summary>
    /// <param name="expectedPieces">Ожидаемые хеши кусков из медиаинфо.</param>
    public async Task<MediaFetchResult> FetchAsync(
        string channelId,
        MediaOffer offer,
        IReadOnlyList<byte[]> expectedPieces,
        CancellationToken cancellationToken = default,
        MediaKind kind = MediaKind.Photo)
    {
        // Передачи приостановлены по условиям сети или питания (MD-06): файл
        // не скачивается, причина возвращается наружу и видна в интерфейсе.
        var blockReason = await GetBlockReasonAsync(cancellationToken).ConfigureAwait(false);
        if (blockReason is not null)
        {
            return new MediaFetchResult(false, blockReason, null, 0);
        }

        // Место под файл освобождается до загрузки (MD-05, AC-05).
        if (_policy is not null)
        {
            await _policy.ApplyQuotaAsync(offer.Size, cancellationToken).ConfigureAwait(false);
        }

        _cache.Track(offer.MediaId, kind, offer.Size, 0, channelId);

        // Активная загрузка не вытесняется, пока идёт приём (MD-05).
        _cache.SetActive(offer.MediaId, true);

        try
        {
            return await FetchCoreAsync(channelId, offer, expectedPieces, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _cache.SetActive(offer.MediaId, false);
        }
    }

    /// <summary>
    /// Докачка файла по описанию раздачи из подписанного события (§8.5, шаг 3):
    /// куски берутся только у пиров, файл проверяется по подписанному SHA-256
    /// и по хешам кусков из медиаинфо, и только потом попадает в кэш.
    /// </summary>
    /// <param name="attachment">Вложение из подписанного события поста.</param>
    public async Task<MediaFetchResult> FetchAttachmentAsync(
        string channelId,
        MediaAttachment attachment,
        CancellationToken cancellationToken = default)
    {
        var metainfo = attachment.Metainfo;
        if (metainfo is null || string.IsNullOrEmpty(metainfo.Infohash))
        {
            return new MediaFetchResult(false, "В посте нет описания раздачи.", null, 0);
        }

        if (attachment.Size <= 0)
        {
            return new MediaFetchResult(false, "В посте не указан размер файла.", null, 0);
        }

        var pieceLength = (int)metainfo.PieceLength;
        if (pieceLength <= 0)
        {
            return new MediaFetchResult(false, "В посте указана неверная длина куска.", null, 0);
        }

        // Подписанный хеш файла — из события поста: объявление раздачи ему не доверяют.
        var offer = new MediaOffer(
            metainfo.Infohash,
            metainfo.Infohash,
            attachment.Sha256 ?? string.Empty,
            attachment.Size,
            pieceLength,
            (int)((attachment.Size + pieceLength - 1) / pieceLength));

        var kind = string.Equals(attachment.Kind, MediaKinds.Video, StringComparison.Ordinal)
            ? MediaKind.Video
            : MediaKind.Photo;

        return await FetchAsync(channelId, offer, ExpectedPieces(metainfo), cancellationToken, kind)
            .ConfigureAwait(false);
    }

    /// <summary>Хеши кусков из медиаинфо: слой кусков разобран по 32 байта на хеш.</summary>
    private static IReadOnlyList<byte[]> ExpectedPieces(TorrentMetainfo metainfo)
    {
        var file = metainfo.Files.FirstOrDefault();
        if (file is null || string.IsNullOrEmpty(file.PieceLayer))
        {
            return [];
        }

        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(file.PieceLayer);
        }
        catch (FormatException)
        {
            return [];
        }

        var result = new List<byte[]>();
        for (var offset = 0; offset + 32 <= blob.Length; offset += 32)
        {
            result.Add(blob.AsSpan(offset, 32).ToArray());
        }

        return result;
    }

    private async Task<MediaFetchResult> FetchCoreAsync(
        string channelId,
        MediaOffer offer,
        IReadOnlyList<byte[]> expectedPieces,
        CancellationToken cancellationToken)
    {
        var missing = new List<int>();
        for (var index = 0; index < offer.PieceCount; index++)
        {
            if (_cache.LoadPiece(offer.MediaId, index) is null)
            {
                missing.Add(index);
            }
        }

        foreach (var index in missing)
        {
            await _network.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Media, channelId, BuildRequest(offer.MediaId, index)),
                cancellationToken).ConfigureAwait(false);
        }

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline && missing.Count > 0)
        {
            await PumpAsync(cancellationToken).ConfigureAwait(false);
            missing.RemoveAll(index => _cache.LoadPiece(offer.MediaId, index) is not null);

            if (missing.Count > 0)
            {
                // Запрос повторяется: gossipsub не хранит сообщения для ещё не подключённых пиров.
                foreach (var index in missing)
                {
                    await _network.PublishMessageAsync(
                        new SyncMessage(SyncMessageKinds.Media, channelId, BuildRequest(offer.MediaId, index)),
                        cancellationToken).ConfigureAwait(false);
                }

                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            }
        }

        if (missing.Count > 0)
        {
            return new MediaFetchResult(false, $"Не получены куски: {string.Join(", ", missing)}", null, 0);
        }

        // Проверка кусков по хешам из медиаинфо (§4.4).
        var buffer = new MemoryStream();
        for (var index = 0; index < offer.PieceCount; index++)
        {
            var piece = _cache.LoadPiece(offer.MediaId, index);
            if (piece is null)
            {
                return new MediaFetchResult(false, $"Кусок {index} не найден.", null, 0);
            }

            // Проверка куска по хешу слоя из медиаинфо (корень поддерева Меркла, BEP 52).
            if (index < expectedPieces.Count)
            {
                var expected = Convert.ToHexString(expectedPieces[index]).ToLowerInvariant();
                var actual = Convert.ToHexString(MediaPieceHasher.ComputeChunkHash(piece, offer.PieceLength)).ToLowerInvariant();
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    return new MediaFetchResult(false, $"Кусок {index} не прошёл проверку хеша.", null, 0);
                }
            }

            buffer.Write(piece);
        }

        var content = buffer.ToArray();

        // Проверка файла целиком по SHA-256 (AC-03).
        if (!string.IsNullOrEmpty(offer.Sha256)
            && !string.Equals(Hash(content), offer.Sha256, StringComparison.Ordinal))
        {
            return new MediaFetchResult(false, "Файл не прошёл проверку по SHA-256.", null, 0);
        }

        _cache.SaveFile(offer.MediaId, content);
        return new MediaFetchResult(true, null, content, content.LongLength);
    }

    /// <summary>
    /// Обслуживание входящих сообщений раздачи: отдача запрошенных кусков и приём кусков.
    /// </summary>
    public async Task<int> PumpAsync(CancellationToken cancellationToken = default)
    {
        var served = 0;

        foreach (var message in await _network.ReceiveMessagesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!string.Equals(message.Kind, SyncMessageKinds.Media, StringComparison.Ordinal))
            {
                continue;
            }

            var action = message.Payload["action"]?.GetValue<string>() ?? string.Empty;

            if (string.Equals(action, MediaMessageKinds.Request, StringComparison.Ordinal))
            {
                // Кусок не отдаётся, когда передачи приостановлены (MD-06).
                if (await GetBlockReasonAsync(cancellationToken).ConfigureAwait(false) is not null)
                {
                    continue;
                }

                var mediaId = message.Payload["mediaId"]?.GetValue<string>() ?? string.Empty;
                var index = message.Payload["index"]?.GetValue<int>() ?? -1;
                var piece = _cache.LoadPiece(mediaId, index);
                if (piece is null)
                {
                    continue;
                }

                _cache.AddUploaded(mediaId, piece.Length);

                var response = new MediaPieceMessage(mediaId, index, Hash(piece), piece);
                var body = response.ToJson();
                body["action"] = MediaMessageKinds.Piece;

                await _network.PublishMessageAsync(
                    new SyncMessage(SyncMessageKinds.Media, message.Channel, body),
                    cancellationToken).ConfigureAwait(false);
                served++;
            }
            else if (string.Equals(action, MediaMessageKinds.Piece, StringComparison.Ordinal))
            {
                var piece = MediaPieceMessage.FromJson(message.Payload);
                if (piece is null)
                {
                    continue;
                }

                // Куски с чужим хешем не сохраняются: файл не будет собран из них.
                var expected = Convert.ToHexString(SHA256.HashData(piece.Data)).ToLowerInvariant();
                if (!string.Equals(expected, piece.Sha256, StringComparison.Ordinal))
                {
                    continue;
                }

                _cache.SavePiece(piece.MediaId, piece.Index, piece.Data);
                _cache.AddReceived(piece.MediaId, piece.Data.Length);
            }
        }

        return served;
    }

    private static JsonObject BuildOffer(MediaOffer offer)
    {
        var body = offer.ToJson();
        body["action"] = MediaMessageKinds.Offer;
        return body;
    }

    private static JsonObject BuildRequest(string mediaId, int index) => new()
    {
        ["action"] = MediaMessageKinds.Request,
        ["mediaId"] = mediaId,
        ["index"] = index,
    };

    private static byte[] Slice(byte[] content, int index, int pieceLength)
    {
        var offset = index * pieceLength;
        var length = Math.Min(pieceLength, content.Length - offset);
        return content.AsSpan(offset, length).ToArray();
    }

    private static string Hash(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}

/// <summary>Результат получения медиаобъекта по P2P.</summary>
public sealed record MediaFetchResult(bool Received, string? Error, byte[]? Content, long Size);
