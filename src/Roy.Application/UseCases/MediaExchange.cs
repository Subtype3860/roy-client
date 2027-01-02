using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Media;

namespace Roy.Application.UseCases;

/// <summary>
/// Раздача медиаобъектов по торрент-рою (§5.7, §8.5, §4.2): автор отдаёт файл в раздачу
/// BitTorrent v2, а в сеть libp2p уходит только объявление раздачи с адресом пира.
/// Читатель получает файл из роя, сверяет его с подписанным SHA-256 и со слоем кусков
/// из медиаинфо и только потом кладёт в кэш. Файл, не прошедший проверку, не показывается
/// и не сидируется (§5.8).
/// </summary>
public sealed class MediaExchange
{
    /// <summary>Сколько ждём объявления раздачи, прежде чем признать пира недоступным.</summary>
    private static readonly TimeSpan PeerWaitTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Как часто повторяется запрос объявления, пока пир не найден.</summary>
    private static readonly TimeSpan PeerRequestInterval = TimeSpan.FromSeconds(2);

    private readonly IMediaCache _cache;
    private readonly INetworkSyncTransport _network;
    private readonly ITorrentSwarm _swarm;
    private readonly MediaPolicyEngine? _policy;

    /// <summary>Свои раздачи: по инфохэшу — объявление с адресом пира.</summary>
    private readonly ConcurrentDictionary<string, MediaOffer> _announced = new(StringComparer.Ordinal);

    public MediaExchange(
        IMediaCache cache,
        INetworkSyncTransport network,
        ITorrentSwarm swarm,
        MediaPolicyEngine? policy = null)
    {
        _cache = cache;
        _network = network;
        _swarm = swarm;
        _policy = policy;

        // Объявления раздачи приходят подпиской: они не попадают в общую очередь
        // и не забираются потоком синхронизации (§8.2).
        _ = network.SubscribeMessages(SyncMessageKinds.Media, OnMediaMessage);
    }

    public bool IsAvailable => _network.IsAvailable && _swarm.IsAvailable;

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
    /// Автор: файл кладётся в кэш и в раздачу роя, а пиры узнают о раздаче
    /// из объявления в сети libp2p (§5.7, §8.5).
    /// </summary>
    public async Task<MediaOffer> ShareAsync(
        string channelId,
        TorrentMetainfo metainfo,
        byte[] content,
        CancellationToken cancellationToken = default,
        MediaKind kind = MediaKind.Photo)
    {
        if (string.IsNullOrEmpty(metainfo.Infohash))
        {
            throw new ArgumentException("Описание раздачи без инфохэша.", nameof(metainfo));
        }

        var mediaId = metainfo.Infohash;
        var pieceLength = (int)metainfo.PieceLength;

        // Место под файл освобождается до раскладки: квота хранилища соблюдается (MD-05).
        if (_policy is not null)
        {
            await _policy.ApplyQuotaAsync(content.LongLength, cancellationToken).ConfigureAwait(false);
        }

        // Учёт записи: вид, объём, прогресс и длина куска — для «Хранилища»
        // и порядка вытеснения (MD-11).
        _cache.Track(mediaId, kind, content.LongLength, content.LongLength, channelId, pieceLength);

        // Файл кладётся в кэш целиком: свой пост автор смотрит сразу, а встроенный
        // плеер открывает только файлы кэша (PL-01, PL-04).
        _cache.SaveFile(mediaId, content);

        // Число кусков в описании раздачи: их целостность проверяется по слою из медиаинфо.
        var pieceCount = content.Length == 0 ? 0 : (content.Length + pieceLength - 1) / pieceLength;

        var offer = new MediaOffer(
            mediaId,
            metainfo.Infohash,
            Hash(content),
            content.LongLength,
            pieceLength,
            pieceCount);

        // Раздача объявляется в сеть, только когда передачи разрешены (MD-06):
        // при тарифицируемой сети или питании от батареи файл лежит в кэше,
        // но пиры о нём не узнают.
        if (await GetBlockReasonAsync(cancellationToken).ConfigureAwait(false) is not null)
        {
            return offer;
        }

        // Файл встаёт в раздачу роя: куски идут протоколом v2, а не по топику (§4.2).
        var seed = await _swarm.SeedAsync(metainfo, content, cancellationToken).ConfigureAwait(false);
        if (!seed.Seeded || string.IsNullOrEmpty(seed.Address))
        {
            return offer;
        }

        var announced = offer with { SwarmAddress = seed.Address };

        // Своя раздача запоминается: на запрос читателя узел отвечает адресом пира.
        _announced[mediaId] = announced;

        await PublishAsync(channelId, announced, cancellationToken).ConfigureAwait(false);

        return announced;
    }

    /// <summary>
    /// Читатель: файл забирается из роя по подписанному описанию раздачи,
    /// сверяется с подписанным SHA-256 и со слоем кусков из медиаинфо
    /// и только потом попадает в кэш (§8.5, шаг 3).
    /// </summary>
    public async Task<MediaFetchResult> FetchAsync(
        string channelId,
        TorrentMetainfo metainfo,
        string? expectedSha256,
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

        if (string.IsNullOrEmpty(metainfo.Infohash))
        {
            return new MediaFetchResult(false, "В посте нет описания раздачи.", null, 0);
        }

        var mediaId = metainfo.Infohash;
        var size = metainfo.Files.Count > 0 ? metainfo.Files[0].Size : 0;

        // Место под файл освобождается до загрузки (MD-05, AC-05).
        if (_policy is not null)
        {
            await _policy.ApplyQuotaAsync(size, cancellationToken).ConfigureAwait(false);
        }

        // Учёт записи: объём уже скачанного известен из кэша — после перезапуска
        // прогресс не сбрасывается в ноль (AC-14). Объём берётся из учёта,
        // без чтения файла: иначе опрос приёма читает диск целиком (AC-22).
        _cache.Track(mediaId, kind, size, _cache.ReceivedBytes(mediaId), channelId, (int)metainfo.PieceLength);

        // Активная загрузка не вытесняется, пока идёт приём (MD-05).
        _cache.SetActive(mediaId, true);

        try
        {
            return await FetchCoreAsync(channelId, metainfo, expectedSha256, kind, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _cache.SetActive(mediaId, false);
        }
    }

    /// <summary>
    /// Докачка файла по описанию раздачи из подписанного события (§8.5, шаг 3):
    /// файл берётся из роя, проверяется по подписанному SHA-256 и по хешам кусков
    /// из медиаинфо, и только потом попадает в кэш.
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

        var kind = string.Equals(attachment.Kind, MediaKinds.Video, StringComparison.Ordinal)
            ? MediaKind.Video
            : MediaKind.Photo;

        // Подписанный хеш файла — из события поста: объявлению раздачи не доверяют.
        return await FetchAsync(channelId, metainfo, attachment.Sha256, cancellationToken, kind).ConfigureAwait(false);
    }

    private async Task<MediaFetchResult> FetchCoreAsync(
        string channelId,
        TorrentMetainfo metainfo,
        string? expectedSha256,
        MediaKind kind,
        CancellationToken cancellationToken)
    {
        var mediaId = metainfo.Infohash;

        // Файл уже есть в кэше: повторно качать нечего (AC-14).
        var cached = _cache.LoadFile(mediaId);
        if (cached is not null && Matches(cached, expectedSha256, metainfo))
        {
            _cache.Track(mediaId, kind, cached.LongLength, cached.LongLength, channelId, (int)metainfo.PieceLength);
            return new MediaFetchResult(true, null, cached, cached.LongLength);
        }

        // Пир раздачи приходит из объявления в сети libp2p: если объявление не
        // дошло, узел повторяет запрос — адрес пира знает только автор раздачи (§4.2).
        await WaitForPeerAsync(channelId, mediaId, cancellationToken).ConfigureAwait(false);

        var fetched = await _swarm.FetchAsync(metainfo, expectedSha256, cancellationToken).ConfigureAwait(false);
        if (!fetched.Received || fetched.Content is null)
        {
            return new MediaFetchResult(false, fetched.Error ?? "Файл не получен из роя.", null, 0);
        }

        var content = fetched.Content;

        // Проверка файла целиком по подписанному SHA-256 (AC-03).
        if (!string.IsNullOrEmpty(expectedSha256) &&
            !string.Equals(Hash(content), expectedSha256, StringComparison.Ordinal))
        {
            return new MediaFetchResult(false, "Файл не совпал с подписанным хешем.", null, 0);
        }

        // Проверка кусков по слою из медиаинфо (§4.4): битый файл в кэш не попадает.
        if (!PiecesMatch(content, metainfo))
        {
            return new MediaFetchResult(false, "Кусок файла не совпал с описанием раздачи.", null, 0);
        }

        _cache.SaveFile(mediaId, content);
        _cache.Track(mediaId, kind, content.LongLength, content.LongLength, channelId, (int)metainfo.PieceLength);

        // Скачанное раздаётся дальше: сидируется только то, что реально сохранено (§5.7).
        if (await GetBlockReasonAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            var seed = await _swarm.SeedAsync(metainfo, content, cancellationToken).ConfigureAwait(false);
            if (seed.Seeded && !string.IsNullOrEmpty(seed.Address))
            {
                // Файл уходит дальше по рою: объявление обновляется, пиры знают адрес.
                var announced = BuildOffer(metainfo, content, seed.Address!);
                _announced[mediaId] = announced;
                await PublishAsync(channelId, announced, cancellationToken).ConfigureAwait(false);
            }
        }

        return new MediaFetchResult(true, null, content, content.LongLength);
    }

    /// <summary>Совпадение файла с подписанным описанием раздачи.</summary>
    private static bool Matches(byte[] content, string? expectedSha256, TorrentMetainfo metainfo)
    {
        if (!string.IsNullOrEmpty(expectedSha256) &&
            !string.Equals(Hash(content), expectedSha256, StringComparison.Ordinal))
        {
            return false;
        }

        return PiecesMatch(content, metainfo);
    }

    /// <summary>
    /// Сверка кусков файла со слоем кусков из подписанного описания (§4.4).
    /// Хеш куска — корень поддерева Меркла, как его считает движок (BEP 52).
    /// </summary>
    private static bool PiecesMatch(byte[] content, TorrentMetainfo metainfo)
    {
        var file = metainfo.Files.FirstOrDefault();
        if (file is null || string.IsNullOrEmpty(file.PieceLayer))
        {
            // Слоя нет: целостность подтверждается только общим SHA-256 файла.
            return true;
        }

        IReadOnlyList<byte[]> layer;
        try
        {
            layer = MediaPieceHasher.ParseLayer(file.PieceLayer);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        var pieceLength = (int)metainfo.PieceLength;
        for (var index = 0; index < layer.Count; index++)
        {
            var offset = (long)index * pieceLength;
            if (offset >= content.Length)
            {
                return false;
            }

            var length = (int)Math.Min(pieceLength, content.Length - offset);
            var chunk = content.AsSpan((int)offset, length).ToArray();
            if (!CryptographicOperations.FixedTimeEquals(MediaPieceHasher.ComputeChunkHash(chunk, pieceLength), layer[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Обработка одного сообщения раздачи: объявление превращается в адрес пира роя,
    /// а на запрос читателя узел отвечает адресом своей раздачи.
    /// </summary>
    /// <returns>true — сообщение принято.</returns>
    public Task<bool> HandleMessageAsync(SyncMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Handle(message));
    }

    /// <summary>
    /// Сообщение раздачи из подписки: адрес пира уходит в рой, а на запрос читателя
    /// узел отвечает своей раздачей (§4.2).
    /// </summary>
    private void OnMediaMessage(SyncMessage message)
    {
        try
        {
            Handle(message);
        }
        catch (Exception)
        {
            // Ошибка разбора объявления не должна ронять приём сообщений.
        }
    }

    /// <summary>Разбор сообщения раздачи: объявление или запрос объявления.</summary>
    private bool Handle(SyncMessage message)
    {
        var action = message.Payload["action"]?.GetValue<string>() ?? string.Empty;
        if (string.Equals(action, MediaMessageKinds.Need, StringComparison.Ordinal))
        {
            AnswerNeed(message);
            return true;
        }

        return ApplyOffer(message);
    }

    /// <summary>
    /// Ответ на запрос объявления: читатель узнаёт адрес пира нашей раздачи.
    /// Отвечаем только по тем раздачам, что действительно идут из роя: вытесненный
    /// из кэша файл адрес не объявляет (MD-05).
    /// </summary>
    private void AnswerNeed(SyncMessage message)
    {
        var need = MediaNeed.FromJson(message.Payload);
        if (need is null || string.IsNullOrEmpty(message.Channel))
        {
            return;
        }

        if (!_announced.TryGetValue(need.Infohash, out var offer) || !_swarm.IsSeeding(need.Infohash))
        {
            return;
        }

        _ = PublishAsync(message.Channel, offer, CancellationToken.None);
    }

    /// <summary>Объявление раздачи: адрес пира, у которого берётся файл (§8.5, шаг 3).</summary>
    private bool ApplyOffer(SyncMessage message)
    {
        if (!string.Equals(message.Kind, SyncMessageKinds.Media, StringComparison.Ordinal))
        {
            return false;
        }

        var action = message.Payload["action"]?.GetValue<string>() ?? string.Empty;
        if (!string.Equals(action, MediaMessageKinds.Offer, StringComparison.Ordinal))
        {
            return false;
        }

        var offer = MediaOffer.FromJson(message.Payload);
        if (offer is null || string.IsNullOrEmpty(offer.Infohash) || string.IsNullOrEmpty(offer.SwarmAddress))
        {
            return false;
        }

        _swarm.AddPeer(offer.Infohash, offer.SwarmAddress!);
        return true;
    }

    /// <summary>
    /// Ожидание объявления раздачи: пир приходит из сети libp2p, и без него
    /// файла взять неоткуда (§8.5, шаг 3). Объявление могло не дойти — сеть
    /// топика в этот момент ещё не собралась, поэтому узел повторяет запрос
    /// и получает адрес пира в ответе автора раздачи (§4.2).
    /// </summary>
    private async Task WaitForPeerAsync(string channelId, string infohash, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + PeerWaitTimeout;
        var nextRequest = DateTime.MinValue;

        while (DateTime.UtcNow < deadline)
        {
            if (_swarm.HasPeer(infohash))
            {
                return;
            }

            if (DateTime.UtcNow >= nextRequest)
            {
                nextRequest = DateTime.UtcNow + PeerRequestInterval;
                await RequestOfferAsync(channelId, infohash, cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Запрос объявления раздачи: автору пира нужен инфохэш файла.</summary>
    private async Task RequestOfferAsync(string channelId, string infohash, CancellationToken cancellationToken)
    {
        var body = new MediaNeed(infohash).ToJson();
        body["action"] = MediaMessageKinds.Need;

        await _network.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Media, channelId, body),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Объявление раздачи уходит в сеть libp2p (§4.2).</summary>
    private async Task PublishAsync(string channelId, MediaOffer offer, CancellationToken cancellationToken)
    {
        try
        {
            await _network.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Media, channelId, OfferPayload(offer)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Сеть недоступна: файл остаётся в раздаче, объявление уйдёт позже.
        }
    }

    /// <summary>Тело сообщения объявления раздачи.</summary>
    private static JsonObject OfferPayload(MediaOffer offer)
    {
        var body = offer.ToJson();
        body["action"] = MediaMessageKinds.Offer;
        return body;
    }

    /// <summary>Объявление раздачи собирается из описания и принятого файла (AC-03).</summary>
    private static MediaOffer BuildOffer(TorrentMetainfo metainfo, byte[] content, string swarmAddress)
    {
        var pieceLength = (int)metainfo.PieceLength;
        var pieceCount = content.Length == 0 ? 0 : (content.Length + pieceLength - 1) / pieceLength;

        return new MediaOffer(
            metainfo.Infohash,
            metainfo.Infohash,
            Hash(content),
            content.LongLength,
            pieceLength,
            pieceCount,
            swarmAddress);
    }

    private static string Hash(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}

/// <summary>Результат получения медиаобъекта из роя.</summary>
public sealed record MediaFetchResult(bool Received, string? Error, byte[]? Content, long Size);
