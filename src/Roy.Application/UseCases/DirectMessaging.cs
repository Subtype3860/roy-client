using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Channels;
using Roy.Core.Messages;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Личные сообщения (§5.9, DM-01…DM-08): шифрование для получателя, подпись отправителя,
/// локальная очередь при офлайне и статусы доставки.
/// </summary>
public sealed class DirectMessaging
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IDirectMessageCrypto _crypto;
    private readonly INetworkSyncTransport _network;
    private readonly IClock _clock;

    public DirectMessaging(
        ILocalStore store,
        IIdentityVault vault,
        IEd25519Signer signer,
        IDirectMessageCrypto crypto,
        INetworkSyncTransport network,
        IClock clock)
    {
        _store = store;
        _vault = vault;
        _signer = signer;
        _crypto = crypto;
        _network = network;
        _clock = clock;
    }

    /// <summary>История переписки с собеседником (DM-03).</summary>
    public Task<IReadOnlyList<DirectMessageRecord>> HistoryAsync(
        string peerEd25519Key,
        CancellationToken cancellationToken = default)
        => _store.LoadDirectMessagesAsync(peerEd25519Key, cancellationToken);

    /// <summary>
    /// Отправка сообщения (DM-02, DM-03): конверт шифруется для получателя и подписывается.
    /// Если сети нет, сообщение остаётся в локальной очереди (DM-04).
    /// </summary>
    public async Task<DirectMessageRecord> SendAsync(
        string peerEd25519Key,
        string peerX25519Key,
        string channelId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Пустое сообщение не отправляется.", nameof(text));
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        byte[] recipientKey;
        try
        {
            recipientKey = DecodeKey(peerX25519Key);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("Ключ получателя неизвестен: сообщение нельзя зашифровать.");
        }

        // Пустой или короткий ключ — тоже не ключ: об этом сказано прямо,
        // а не исключением криптографии (DM-02).
        if (recipientKey.Length != X25519KeyLength)
        {
            throw new InvalidOperationException("Ключ получателя неизвестен: сообщение нельзя зашифровать.");
        }

        var record = new DirectMessageRecord(
            Guid.NewGuid().ToString("N"),
            peerEd25519Key,
            peerX25519Key,
            channelId,
            Outgoing: true,
            text,
            DirectMessageStatus.Waiting,
            _clock.UtcNow,
            DeliveredAt: null);

        await _store.SaveDirectMessageAsync(record, cancellationToken).ConfigureAwait(false);

        var published = await PublishAsync(record, identity, recipientKey, cancellationToken).ConfigureAwait(false);
        if (published)
        {
            // Подтверждение доставки может прийти раньше, чем обновится статус:
            // быстрый получатель отвечает сразу. Тогда статус уже «доставлено»,
            // и затирать его словом «отправлено» нельзя (DM-03).
            var stored = (await _store
                    .LoadDirectMessagesAsync(record.PeerEd25519Key, cancellationToken)
                    .ConfigureAwait(false))
                .FirstOrDefault(item => string.Equals(item.Id, record.Id, StringComparison.Ordinal));

            if (stored is not null && stored.Status == DirectMessageStatus.Delivered)
            {
                record = record with { Status = DirectMessageStatus.Delivered };
            }
            else
            {
                await _store
                    .UpdateDirectMessageStatusAsync(record.Id, DirectMessageStatus.Sent, null, cancellationToken)
                    .ConfigureAwait(false);

                record = record with { Status = DirectMessageStatus.Sent };
            }
        }

        return record;
    }

    /// <summary>
    /// Обработка входящего конверта: проверка отправителя по манифестам, проверка подписи,
    /// расшифровка и сохранение в истории. Заблокированные авторы не принимаются (DM-06).
    /// </summary>
    public async Task<DirectMessageRecord?> ReceiveAsync(
        SyncMessage message,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(message.Kind, SyncMessageKinds.Direct, StringComparison.Ordinal))
        {
            return null;
        }

        var envelope = DirectMessageEnvelope.FromJson(message.Payload);
        if (envelope is null)
        {
            return null;
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        // Сообщение адресовано нам: иначе это не наш диалог.
        if (!string.Equals(envelope.To, identity.Fingerprint, StringComparison.Ordinal))
        {
            return null;
        }

        var sender = await FindSenderAsync(envelope.From, cancellationToken).ConfigureAwait(false);
        if (sender is null)
        {
            // Отправитель не входит в состав ни одного подписанного канала: доверия нет.
            return null;
        }

        if (!_signer.Verify(envelope.Signature, envelope.BuildSigningBytes(), sender.Ed25519PublicKey))
        {
            return null;
        }

        byte[] plaintext;
        try
        {
            plaintext = _crypto.Open(
                envelope.Ciphertext,
                envelope.EphemeralPublicKey,
                envelope.Nonce,
                identity.Keys.X25519SecretKey,
                envelope.BuildAssociatedData());
        }
        catch (Exception)
        {
            // Конверт не расшифровывается: значит, он не для нас или повреждён.
            return null;
        }

        // Расшифрованное тело приходит из сети: битый JSON — отказ, а не падение (AC-13).
        var body = DirectMessageBody.FromJson(JsonRead.ParseObject(plaintext));
        if (body is null)
        {
            return null;
        }

        var existing = await _store.LoadDirectMessagesAsync(envelope.From, cancellationToken).ConfigureAwait(false);
        if (existing.Any(item => string.Equals(item.Id, envelope.Id, StringComparison.Ordinal)))
        {
            return null;
        }

        var record = new DirectMessageRecord(
            envelope.Id,
            envelope.From,
            sender.X25519PublicKey,
            sender.ChannelId,
            Outgoing: false,
            body.Text,
            DirectMessageStatus.Delivered,
            envelope.CreatedAt,
            _clock.UtcNow);

        await _store.SaveDirectMessageAsync(record, cancellationToken).ConfigureAwait(false);

        // Подтверждение доставки: отправитель переводит сообщение в «доставлено» (DM-03).
        await PublishAckAsync(envelope, cancellationToken).ConfigureAwait(false);

        return record;
    }

    /// <summary>
    /// Повторная отправка очереди: сообщения, оставшиеся без подтверждения, уходят снова (DM-04).
    /// </summary>
    public async Task<int> FlushAsync(CancellationToken cancellationToken = default)
    {
        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var sent = 0;

        foreach (var record in await _store
                     .LoadDirectMessagesAsync(string.Empty, cancellationToken)
                     .ConfigureAwait(false))
        {
            if (!record.Outgoing || record.Status == DirectMessageStatus.Delivered)
            {
                continue;
            }

            if (string.IsNullOrEmpty(record.PeerX25519Key))
            {
                continue;
            }

            byte[] recipientKey;
            try
            {
                recipientKey = DecodeKey(record.PeerX25519Key);
            }
            catch (FormatException)
            {
                continue;
            }

            if (await PublishAsync(record, identity, recipientKey, cancellationToken).ConfigureAwait(false))
            {
                sent++;
            }
        }

        return sent;
    }

    /// <summary>Публикация конверта в топик диалога.</summary>
    private async Task<bool> PublishAsync(
        DirectMessageRecord record,
        Roy.Core.Identity.Identity identity,
        byte[] recipientKey,
        CancellationToken cancellationToken)
    {
        if (!_network.IsAvailable)
        {
            return false;
        }

        var body = new DirectMessageBody(record.Text);
        var plaintext = CanonicalJson.Serialize(body.ToJson());

        var draft = new DirectMessageEnvelope(
            record.Id,
            identity.Fingerprint,
            record.PeerEd25519Key,
            record.CreatedAt,
            Array.Empty<byte>(),
            Array.Empty<byte>(),
            Array.Empty<byte>(),
            Array.Empty<byte>());

        var sealedBox = _crypto.Seal(plaintext, recipientKey, draft.BuildAssociatedData());
        var envelope = draft with
        {
            Nonce = sealedBox.Nonce,
            EphemeralPublicKey = sealedBox.EphemeralPublicKey,
            Ciphertext = sealedBox.Ciphertext,
        };

        var signature = _signer.Sign(
            envelope.BuildSigningBytes(),
            identity.Keys.Ed25519SecretKey,
            identity.Keys.Ed25519PublicKey);

        var signed = envelope with { Signature = signature };
        var topic = DirectMessageTopic.For(identity.Fingerprint, record.PeerEd25519Key);
        _network.SubscribeTopic(topic);

        await _network
            .PublishMessageAsync(new SyncMessage(SyncMessageKinds.Direct, topic, signed.ToJson()), cancellationToken)
            .ConfigureAwait(false);

        return true;
    }

    /// <summary>Подтверждение доставки: получатель сообщает отправителю, что конверт доставлен.</summary>
    private async Task PublishAckAsync(DirectMessageEnvelope envelope, CancellationToken cancellationToken)
    {
        var topic = DirectMessageTopic.For(envelope.From, envelope.To);
        var body = new JsonObject
        {
            ["id"] = envelope.Id,
            ["from"] = envelope.To,
            ["to"] = envelope.From,
        };

        await _network
            .PublishMessageAsync(new SyncMessage(SyncMessageKinds.DirectAck, topic, body), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Обработка подтверждения доставки: статус сообщения меняется на «доставлено».</summary>
    public async Task<bool> ApplyAckAsync(SyncMessage message, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(message.Kind, SyncMessageKinds.DirectAck, StringComparison.Ordinal))
        {
            return false;
        }

        var id = message.Payload["id"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id))
        {
            return false;
        }

        await _store
            .UpdateDirectMessageStatusAsync(id, DirectMessageStatus.Delivered, _clock.UtcNow, cancellationToken)
            .ConfigureAwait(false);

        return true;
    }

    /// <summary>Ищет отправителя среди авторов подписанных каналов: иначе доверия нет (DM-08).</summary>
    private async Task<SenderInfo?> FindSenderAsync(string from, CancellationToken cancellationToken)
    {
        var blocks = await _store.LoadBlocksAsync(cancellationToken).ConfigureAwait(false);

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false))
        {
            var manifest = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
            if (manifest is null)
            {
                continue;
            }

            string knownEd25519;
            string knownX25519;

            if (string.Equals(manifest.Owner.Ed25519PublicKey, from, StringComparison.Ordinal))
            {
                knownEd25519 = manifest.Owner.Ed25519PublicKey;
                knownX25519 = manifest.Owner.X25519PublicKey;
            }
            else
            {
                var author = manifest.Authors.FirstOrDefault(a =>
                    string.Equals(a.Ed25519PublicKey, from, StringComparison.Ordinal));

                if (author is null)
                {
                    continue;
                }

                knownEd25519 = author.Ed25519PublicKey;
                knownX25519 = author.X25519PublicKey;
            }

            // Автор заблокированного канала недоступен для переписки (DM-06).
            if (BlockPolicy.IsBlocked(blocks, channelId, from))
            {
                return null;
            }

            try
            {
                return new SenderInfo(
                    DecodeKey(knownEd25519),
                    knownX25519,
                    channelId);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>Длина ключа X25519 в байтах.</summary>
    private const int X25519KeyLength = 32;

    /// <summary>Публичный ключ из текстового вида «ed25519:&lt;base32&gt;».</summary>
    internal static byte[] DecodeKey(string keyText)
    {
        var body = keyText.StartsWith("ed25519:", StringComparison.Ordinal)
            ? keyText["ed25519:".Length..]
            : keyText.StartsWith("x25519:", StringComparison.Ordinal)
                ? keyText["x25519:".Length..]
                : keyText;

        return Hashing.Base32Decode(body);
    }

    private sealed record SenderInfo(byte[] Ed25519PublicKey, string X25519PublicKey, string ChannelId);
}
