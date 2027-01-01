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
    /// <summary>Число попыток докачки: битый кусок удаляется и скачивается заново (AC-14).</summary>
    private const int MaxFetchAttempts = 3;

    /// <summary>
    /// Сколько кусков держится в запросе одновременно: столько и нужно, чтобы
    /// канал был заполнен, а очередь сообщений не росла (§10.1: раздача в LAN
    /// не менее 5 МБ/с).
    /// </summary>
    private const int MaxOutstandingPieces = 8;

    /// <summary>Наименьшая пауза между попытками: пока передача идёт, ждать нечего.</summary>
    private static readonly TimeSpan MinRequestDelay = TransferBackoff.MinDelay;

    private readonly IMediaCache _cache;
    private readonly INetworkSyncTransport _network;
    private readonly MediaPolicyEngine? _policy;

    /// <summary>Счётчик запросов кусков: делает каждое сообщение уникальным.</summary>
    private int _requestCounter;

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

        // Число кусков в описании раздачи: их целостность проверяется по слою из медиаинфо.
        var pieceCount = content.Length == 0 ? 0 : (content.Length + pieceLength - 1) / pieceLength;

        var offer = new MediaOffer(
            mediaId,
            string.Empty,
            Hash(content),
            content.LongLength,
            pieceLength,
            pieceCount);

        // Учёт записи: вид, объём, прогресс и длина куска — для «Хранилища»
        // и порядка вытеснения (MD-11).
        _cache.Track(mediaId, kind, content.LongLength, content.LongLength, channelId, pieceLength);

        // Файл кладётся в кэш целиком: свой пост автор смотрит сразу, а встроенный
        // плеер открывает только файлы кэша (PL-01, PL-04). Отдельные куски не
        // дублируются: пиру кусок вырезается из файла, поэтому занятое место
        // считается один раз (MD-05).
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

        // Учёт записи: объём уже скачанного известен из кэша — после перезапуска
        // прогресс не сбрасывается в ноль (AC-14). Объём берётся из учёта,
        // без чтения кусков: иначе опрос приёма читает диск целиком (AC-22).
        _cache.Track(offer.MediaId, kind, offer.Size, _cache.ReceivedBytes(offer.MediaId), channelId, offer.PieceLength);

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
        var deadline = DateTime.UtcNow.AddSeconds(60);

        for (var attempt = 1; attempt <= MaxFetchAttempts; attempt++)
        {
            // Недостающие куски: после перезапуска качаются только их, остальное
            // уже лежит в кэше (AC-14).
            var missing = MissingPieces(offer);
            if (missing.Count > 0)
            {
                await RequestMissingAsync(channelId, offer, missing, deadline, cancellationToken).ConfigureAwait(false);

                if (missing.Count > 0)
                {
                    return new MediaFetchResult(false, $"Не получены куски: {string.Join(", ", missing)}", null, 0);
                }
            }

            // Проверка кусков по хешам из медиаинфо (§4.4): несовпавший кусок
            // удаляется и скачивается заново — после обрыва загрузки файл не
            // остаётся битым (AC-14).
            if (RemoveBrokenPieces(offer, expectedPieces).Count > 0)
            {
                continue;
            }

            var content = Assemble(offer);
            if (content is null)
            {
                return new MediaFetchResult(false, "Кусок не найден в кэше.", null, 0);
            }

            // Проверка файла целиком по SHA-256 (AC-03).
            if (!string.IsNullOrEmpty(offer.Sha256)
                && !string.Equals(Hash(content), offer.Sha256, StringComparison.Ordinal))
            {
                // Хеш файла не совпал: куски считаются битыми и удаляются —
                // следующая попытка качает файл начисто (AC-14).
                RemoveAllPieces(offer);
                continue;
            }

            _cache.SaveFile(offer.MediaId, content);
            return new MediaFetchResult(true, null, content, content.LongLength);
        }

        return new MediaFetchResult(false, "Файл не прошёл проверку при повторной загрузке.", null, 0);
    }

    /// <summary>Куски, которых нет в кэше: после перезапуска качаются только они (AC-14).</summary>
    private List<int> MissingPieces(MediaOffer offer)
    {
        var missing = new List<int>();
        for (var index = 0; index < offer.PieceCount; index++)
        {
            // Наличие куска проверяется без чтения данных: иначе опрос приёма
            // читает с диска весь принятый файл (AC-22).
            if (!_cache.HasPiece(offer.MediaId, index))
            {
                missing.Add(index);
            }
        }

        return missing;
    }

    /// <summary>Запрос недостающих кусков и ожидание их прихода.</summary>
    /// <remarks>
    /// Запросы идут окном: в канале держится не больше <see cref="MaxOutstandingPieces"/>
    /// кусков, поэтому канал не забивается сообщениями, а раздача не теряет скорость
    /// из-за редкого опроса (§10.1: сидирование в LAN не менее 5 МБ/с).
    /// </remarks>
    private async Task RequestMissingAsync(
        string channelId,
        MediaOffer offer,
        List<int> missing,
        DateTime deadline,
        CancellationToken cancellationToken)
    {
        // Куски, запрошенные и ещё не пришедшие, и время каждого запроса.
        var requested = new HashSet<int>();
        var lastRequest = new Dictionary<int, DateTime>();
        var delay = MinRequestDelay;

        while (DateTime.UtcNow < deadline && missing.Count > 0)
        {
            await PumpAsync(cancellationToken).ConfigureAwait(false);

            // Пришедшие куски убираются из списка недостающих. Наличие куска
            // проверяется без чтения данных: опрос идёт много раз (AC-22).
            var arrived = 0;
            for (var index = missing.Count - 1; index >= 0; index--)
            {
                if (!_cache.HasPiece(offer.MediaId, missing[index]))
                {
                    continue;
                }

                requested.Remove(missing[index]);
                missing.RemoveAt(index);
                arrived++;
            }

            if (missing.Count == 0)
            {
                break;
            }

            // Окно запросов заполняется целиком: за один проход просятся все
            // свободные слоты. Иначе раздача идёт со скоростью опроса, а не
            // с пропускной способностью канала (§10.1).
            var published = 0;

            foreach (var index in missing)
            {
                if (requested.Count >= MaxOutstandingPieces)
                {
                    break;
                }

                if (!requested.Add(index))
                {
                    continue;
                }

                lastRequest[index] = DateTime.UtcNow;
                await PublishRequestAsync(channelId, offer, index, cancellationToken).ConfigureAwait(false);
                published++;
            }

            // Места в окне нет: самый давно запрошенный кусок запрашивается
            // заново — его ответ, скорее всего, потерян или не дошёл (пир ещё
            // не подключился).
            if (published == 0)
            {
                var oldest = DateTime.MaxValue;
                var retry = -1;

                foreach (var index in missing)
                {
                    if (lastRequest.TryGetValue(index, out var at) && at < oldest)
                    {
                        oldest = at;
                        retry = index;
                    }
                }

                if (retry >= 0)
                {
                    lastRequest[retry] = DateTime.UtcNow;
                    await PublishRequestAsync(channelId, offer, retry, cancellationToken).ConfigureAwait(false);
                }
            }

            // Пауза между попытками: короткая, пока передача идёт, и длинная,
            // когда сеть молчит.
            delay = TransferBackoff.Next(delay, arrived > 0);

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Публикация запроса одного куска.</summary>
    private Task PublishRequestAsync(
        string channelId,
        MediaOffer offer,
        int index,
        CancellationToken cancellationToken)
    {
        // Номер попытки входит в запрос: сообщение gossip отбрасывает повтор
        // с тем же содержимым, поэтому повторный запрос должен отличаться.
        // Иначе потерянный кусок уже не удастся докачать (AC-03).
        var attempt = Interlocked.Increment(ref _requestCounter);
        return _network.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Media, channelId, BuildRequest(offer.MediaId, index, attempt)),
            cancellationToken);
    }

    /// <summary>
    /// Проверка кусков по хешам из медиаинфо (§4.4): несовпавший кусок удаляется
    /// из кэша, чтобы он был скачан заново (AC-14).
    /// </summary>
    private List<int> RemoveBrokenPieces(MediaOffer offer, IReadOnlyList<byte[]> expectedPieces)
    {
        var broken = new List<int>();

        for (var index = 0; index < offer.PieceCount && index < expectedPieces.Count; index++)
        {
            var piece = _cache.LoadPiece(offer.MediaId, index);
            if (piece is null)
            {
                continue;
            }

            // Проверка куска по хешу слоя из медиаинфо (корень поддерева Меркла, BEP 52).
            var expected = Convert.ToHexString(expectedPieces[index]).ToLowerInvariant();
            var actual = Convert.ToHexString(MediaPieceHasher.ComputeChunkHash(piece, offer.PieceLength)).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                _cache.RemovePiece(offer.MediaId, index);
                broken.Add(index);
            }
        }

        return broken;
    }

    /// <summary>Сборка файла из кусков кэша; null — кусок пропал.</summary>
    private byte[]? Assemble(MediaOffer offer)
    {
        var buffer = new MemoryStream();
        for (var index = 0; index < offer.PieceCount; index++)
        {
            var piece = _cache.LoadPiece(offer.MediaId, index);
            if (piece is null)
            {
                return null;
            }

            buffer.Write(piece);
        }

        return buffer.ToArray();
    }

    /// <summary>Удаление всех кусков раздачи: файл скачивается начино (AC-14).</summary>
    private void RemoveAllPieces(MediaOffer offer)
    {
        for (var index = 0; index < offer.PieceCount; index++)
        {
            _cache.RemovePiece(offer.MediaId, index);
        }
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

            if (await HandleMessageAsync(message, cancellationToken).ConfigureAwait(false))
            {
                served++;
            }
        }

        return served;
    }

    /// <summary>
    /// Обработка одного сообщения раздачи: запрошенный кусок отдаётся пиру, пришедший кусок
    /// проверяется и кладётся в кэш. Сообщения раздачи забирает и цикл синхронизации —
    /// общая очередь сообщений одна, и разбор по видам не должен терять куски (AC-03).
    /// </summary>
    /// <returns>true — кусок отдан пиру.</returns>
    public async Task<bool> HandleMessageAsync(SyncMessage message, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(message.Kind, SyncMessageKinds.Media, StringComparison.Ordinal))
        {
            return false;
        }

        var action = message.Payload["action"]?.GetValue<string>() ?? string.Empty;

        if (string.Equals(action, MediaMessageKinds.Request, StringComparison.Ordinal))
        {
            // Кусок не отдаётся, когда передачи приостановлены (MD-06).
            if (await GetBlockReasonAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                return false;
            }

            var mediaId = message.Payload["mediaId"]?.GetValue<string>() ?? string.Empty;
            var index = message.Payload["index"]?.GetValue<int>() ?? -1;
            var piece = _cache.LoadPiece(mediaId, index);
            if (piece is null)
            {
                return false;
            }

            _cache.AddUploaded(mediaId, piece.Length);

            var response = new MediaPieceMessage(mediaId, index, Hash(piece), piece);
            var body = response.ToJson();
            body["action"] = MediaMessageKinds.Piece;

            // Номер попытки переносится в ответ: повторный ответ на тот же
            // запрос должен отличаться, иначе gossip его отбросит (AC-03).
            if (message.Payload["attempt"] is JsonValue attempt &&
                attempt.TryGetValue<int>(out var attemptValue))
            {
                body["attempt"] = attemptValue;
            }

            await _network.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Media, message.Channel, body),
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(action, MediaMessageKinds.Piece, StringComparison.Ordinal))
        {
            var piece = MediaPieceMessage.FromJson(message.Payload);
            if (piece is null)
            {
                return false;
            }

            // Куски с чужим хешем не сохраняются: файл не будет собран из них.
            var expected = Convert.ToHexString(SHA256.HashData(piece.Data)).ToLowerInvariant();
            if (!string.Equals(expected, piece.Sha256, StringComparison.Ordinal))
            {
                return false;
            }

            _cache.SavePiece(piece.MediaId, piece.Index, piece.Data);
            _cache.AddReceived(piece.MediaId, piece.Data.Length);
        }

        return false;
    }

    private static JsonObject BuildOffer(MediaOffer offer)
    {
        var body = offer.ToJson();
        body["action"] = MediaMessageKinds.Offer;
        return body;
    }

    private static JsonObject BuildRequest(string mediaId, int index, int attempt) => new()
    {
        ["action"] = MediaMessageKinds.Request,
        ["mediaId"] = mediaId,
        ["index"] = index,
        ["attempt"] = attempt,
    };

    private static string Hash(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}

/// <summary>Результат получения медиаобъекта по P2P.</summary>
public sealed record MediaFetchResult(bool Received, string? Error, byte[]? Content, long Size);
