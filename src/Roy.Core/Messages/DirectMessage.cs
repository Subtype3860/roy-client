using System.Text;
using System.Text.Json.Nodes;
using Roy.Core.Protocol;

namespace Roy.Core.Messages;

/// <summary>Статус личного сообщения (DM-03).</summary>
public enum DirectMessageStatus
{
    /// <summary>Получателя нет в сети: сообщение ждёт в локальой очереди (DM-04).</summary>
    Waiting,

    /// <summary>Отправлено, подтверждения ещё нет.</summary>
    Sent,

    /// <summary>Доставлено: получатель подтвердил получение.</summary>
    Delivered,

    /// <summary>Ошибка: отправить не удалось.</summary>
    Failed,
}

/// <summary>
/// Тело личного сообщения: только текст в версии 1.0 (DM-07).
/// </summary>
public sealed record DirectMessageBody(string Text, string? ReplyTo = null)
{
    public JsonObject ToJson() => new()
    {
        ["text"] = Text,
        ["replyTo"] = ReplyTo,
    };

    public static DirectMessageBody? FromJson(JsonObject? json)
    {
        if (json is null)
        {
            return null;
        }

        var text = json["text"]?.GetValue<string>();
        if (text is null)
        {
            return null;
        }

        return new DirectMessageBody(text, json["replyTo"]?.GetValue<string>());
    }
}

/// <summary>
/// Конверт личного сообщения (§5.9, DM-02): адресат, время, эфемерный ключ отправителя,
/// nonce, шифротекст и подпись Ed25519. Содержимое конверта доступно только получателю.
/// </summary>
public sealed record DirectMessageEnvelope(
    string Id,
    string From,
    string To,
    DateTimeOffset CreatedAt,
    byte[] Nonce,
    byte[] EphemeralPublicKey,
    byte[] Ciphertext,
    byte[] Signature)
{
    /// <summary>Домен подписи конверта: отделяет личные сообщения от событий канала (§5.3).</summary>
    public const string SignatureDomain = "roy-dm-v1";

    /// <summary>Подписываемое представление конверта: домен и все поля, кроме подписи.</summary>
    public byte[] BuildSigningBytes()
    {
        var buffer = new MemoryStream();
        Write(buffer, Encoding.UTF8.GetBytes(SignatureDomain));
        Write(buffer, Encoding.UTF8.GetBytes(Id));
        Write(buffer, Encoding.UTF8.GetBytes(From));
        Write(buffer, Encoding.UTF8.GetBytes(To));
        Write(buffer, BitConverter.GetBytes(Normalize(CreatedAt).UtcTicks));
        Write(buffer, Nonce);
        Write(buffer, EphemeralPublicKey);
        Write(buffer, Ciphertext);
        return buffer.ToArray();
    }

    /// <summary>
    /// Связанные данные шифрования: адресат, отправитель и время.
    /// Их подмена ломает расшифровку — конверт привязан к диалогу (§5.9).
    /// </summary>
    public byte[] BuildAssociatedData()
    {
        var buffer = new MemoryStream();
        Write(buffer, Encoding.UTF8.GetBytes(Id));
        Write(buffer, Encoding.UTF8.GetBytes(From));
        Write(buffer, Encoding.UTF8.GetBytes(To));
        Write(buffer, BitConverter.GetBytes(Normalize(CreatedAt).UtcTicks));
        return buffer.ToArray();
    }

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["from"] = From,
        ["to"] = To,
        ["createdAt"] = Hashing.FormatTimestamp(CreatedAt),
        ["nonce"] = Convert.ToBase64String(Nonce),
        ["ephemeralPublicKey"] = Convert.ToBase64String(EphemeralPublicKey),
        ["ciphertext"] = Convert.ToBase64String(Ciphertext),
        ["signature"] = Convert.ToBase64String(Signature),
    };

    public static DirectMessageEnvelope? FromJson(JsonObject? json)
    {
        if (json is null)
        {
            return null;
        }

        var id = json["id"]?.GetValue<string>();
        var from = json["from"]?.GetValue<string>();
        var to = json["to"]?.GetValue<string>();

        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
        {
            return null;
        }

        try
        {
            return new DirectMessageEnvelope(
                id,
                from,
                to,
                Hashing.ParseTimestamp(json["createdAt"]?.GetValue<string>() ?? "1970-01-01T00:00:00.000Z"),
                Convert.FromBase64String(json["nonce"]?.GetValue<string>() ?? string.Empty),
                Convert.FromBase64String(json["ephemeralPublicKey"]?.GetValue<string>() ?? string.Empty),
                Convert.FromBase64String(json["ciphertext"]?.GetValue<string>() ?? string.Empty),
                Convert.FromBase64String(json["signature"]?.GetValue<string>() ?? string.Empty));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Время с точностью до миллисекунды: так оно ходит по протоколу (§5.11),
    /// и подпись считается одинаково у отправителя и получателя.
    /// </summary>
    private static DateTimeOffset Normalize(DateTimeOffset value)
        => new(
            value.UtcDateTime.AddTicks(-(value.UtcTicks % TimeSpan.TicksPerMillisecond)),
            TimeSpan.Zero);

    private static void Write(Stream stream, byte[] value)
    {
        stream.Write(value, 0, value.Length);
        stream.WriteByte(0);
    }
}

/// <summary>
/// Топик личного диалога: одинаковый у обеих сторон, определяется парой публичных ключей.
/// </summary>
public static class DirectMessageTopic
{
    /// <summary>Префикс топика личных сообщений.</summary>
    public const string Prefix = "roy-dm-v1/";

    /// <summary>Идентификатор топика для пары собеседников.</summary>
    public static string For(string firstEd25519Key, string secondEd25519Key)
    {
        var first = firstEd25519Key.StartsWith("ed25519:", StringComparison.Ordinal)
            ? firstEd25519Key["ed25519:".Length..]
            : firstEd25519Key;
        var second = secondEd25519Key.StartsWith("ed25519:", StringComparison.Ordinal)
            ? secondEd25519Key["ed25519:".Length..]
            : secondEd25519Key;

        var ordered = string.CompareOrdinal(first, second) <= 0
            ? (first, second)
            : (second, first);

        var digest = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(ordered.Item1 + "|" + ordered.Item2));

        return Prefix + Convert.ToHexString(digest)[..32].ToLowerInvariant();
    }
}

/// <summary>
/// Запись локальной истории личных сообщений (§5.9): текст, направление и статус.
/// Открытый текст не пишется в логи и отдельные файлы.
/// </summary>
public sealed record DirectMessageRecord(
    string Id,
    string PeerEd25519Key,
    string PeerX25519Key,
    string ChannelId,
    bool Outgoing,
    string Text,
    DirectMessageStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DeliveredAt);
