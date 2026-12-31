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

    public MediaExchange(IMediaCache cache, INetworkSyncTransport network)
    {
        _cache = cache;
        _network = network;
    }

    public bool IsAvailable => _network.IsAvailable;

    /// <summary>
    /// Отправитель: сохраняет куски в локальный кэш и объявляет раздачу в сети.
    /// </summary>
    public async Task<MediaOffer> ShareAsync(
        string channelId,
        string mediaId,
        byte[] content,
        int pieceLength,
        CancellationToken cancellationToken = default)
    {
        MediaPieceHasher.ValidatePieceLength(pieceLength);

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

        await _network.PublishMessageAsync(
            new SyncMessage(SyncMessageKinds.Media, channelId, BuildOffer(offer)),
            cancellationToken).ConfigureAwait(false);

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
        CancellationToken cancellationToken = default)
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
                var mediaId = message.Payload["mediaId"]?.GetValue<string>() ?? string.Empty;
                var index = message.Payload["index"]?.GetValue<int>() ?? -1;
                var piece = _cache.LoadPiece(mediaId, index);
                if (piece is null)
                {
                    continue;
                }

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
