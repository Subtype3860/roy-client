using System.Text;

namespace Roy.Core.Protocol;

/// <summary>
/// Чтение меток времени из файла: значение вне диапазона DateTimeOffset — отказ,
/// разбор не должен падать на подделанной метке (AC-13).
/// </summary>
internal static class FileTimestamp
{
    /// <summary>Максимальная метка Unix-времени, представимая в DateTimeOffset (год 9999).</summary>
    private const ulong MaxSeconds = 253402300799UL;

    /// <summary>Читает метку времени из файла; false — значение недопустимо.</summary>
    public static bool TryRead(ulong seconds, out DateTimeOffset value)
    {
        value = default;

        if (seconds > MaxSeconds)
        {
            return false;
        }

        value = DateTimeOffset.FromUnixTimeSeconds((long)seconds);
        return true;
    }
}

/// <summary>
/// Сегмент журнала (§5.11): канонический CBOR-контейнер
/// <c>{v, channel, events[], heads[], createdAt}</c>. Сегмент неизменяем,
/// размер не больше 256 КБ, событий не больше 500. Получатель проверяет каждое
/// событие, его подпись, <c>parents[]</c> и принадлежность каналу.
/// </summary>
public sealed record JournalSegment(
    int Version,
    string Channel,
    IReadOnlyList<byte[]> Events,
    IReadOnlyList<byte[]> Heads,
    DateTimeOffset CreatedAt)
{
    /// <summary>Текущая версия формата сегмента.</summary>
    public const int CurrentVersion = ProtocolVersion.Current;

    /// <summary>Предельный размер сегмента, байт (§5.11).</summary>
    public const int MaxSizeBytes = 256 * 1024;

    /// <summary>Предельное число событий в сегменте (§5.11).</summary>
    public const int MaxEventCount = 500;

    /// <summary>Канонические байты сегмента: одинаковое содержимое даёт одинаковые байты.</summary>
    public byte[] Encode()
        => Cbor.EncodeMap(
        [
            new KeyValuePair<string, Action<CborWriter>>("v", writer => writer.WriteUint((ulong)Version)),
            new KeyValuePair<string, Action<CborWriter>>("channel", writer => writer.WriteText(Channel)),
            new KeyValuePair<string, Action<CborWriter>>("events", writer =>
            {
                writer.WriteArrayHeader(Events.Count);
                foreach (var evt in Events)
                {
                    writer.WriteBytes(evt);
                }
            }),
            new KeyValuePair<string, Action<CborWriter>>("heads", writer =>
            {
                writer.WriteArrayHeader(Heads.Count);
                foreach (var head in Heads)
                {
                    writer.WriteBytes(head);
                }
            }),
            new KeyValuePair<string, Action<CborWriter>>("createdAt", writer => writer.WriteUint((ulong)CreatedAt.ToUnixTimeSeconds())),
        ]);

    /// <summary>
    /// Идентификатор сегмента: SHA-256 от канонических байтов. По нему сегмент
    /// ищется в DHT и проверяется при получении.
    /// </summary>
    public string ContentHash => Hashing.Sha256Hex(Encode());

    /// <summary>Разбор сегмента с проверкой лимитов и версии (§5.11).</summary>
    public static bool TryDecode(byte[] data, out JournalSegment? segment, out string? error)
    {
        segment = null;
        error = null;

        if (data.Length > MaxSizeBytes)
        {
            error = "segment-too-large";
            return false;
        }

        if (!Cbor.TryDecode(data, out var value, out error))
        {
            return false;
        }

        if (value is not CborValue.Map map)
        {
            error = "segment-not-map";
            return false;
        }

        var version = 0;
        string channel = string.Empty;
        var events = new List<byte[]>();
        var heads = new List<byte[]>();
        var createdAt = DateTimeOffset.UnixEpoch;

        foreach (var pair in map.Items)
        {
            if (pair.Key is not CborValue.Text name)
            {
                error = "segment-bad-key";
                return false;
            }

            switch (name.Value)
            {
                case "v":
                    if (pair.Value is not CborValue.Unsigned versionNumber)
                    {
                        error = "segment-bad-version";
                        return false;
                    }

                    version = (int)versionNumber.Value;
                    break;

                case "channel":
                    if (pair.Value is not CborValue.Text channelText)
                    {
                        error = "segment-bad-channel";
                        return false;
                    }

                    channel = channelText.Value;
                    break;

                case "events":
                    if (pair.Value is not CborValue.Array eventItems)
                    {
                        error = "segment-bad-events";
                        return false;
                    }

                    foreach (var item in eventItems.Items)
                    {
                        if (item is not CborValue.Bytes bytes)
                        {
                            error = "segment-bad-event";
                            return false;
                        }

                        events.Add(bytes.Value);
                    }

                    break;

                case "heads":
                    if (pair.Value is not CborValue.Array headItems)
                    {
                        error = "segment-bad-heads";
                        return false;
                    }

                    foreach (var item in headItems.Items)
                    {
                        if (item is not CborValue.Bytes bytes)
                        {
                            error = "segment-bad-head";
                            return false;
                        }

                        heads.Add(bytes.Value);
                    }

                    break;

                case "createdAt":
                    if (pair.Value is not CborValue.Unsigned createdNumber)
                    {
                        error = "segment-bad-created-at";
                        return false;
                    }

                    if (!FileTimestamp.TryRead(createdNumber.Value, out createdAt))
                    {
                        error = "segment-bad-created-at";
                        return false;
                    }

                    break;

                default:
                    // Неизвестные поля игнорируются (§5.11).
                    break;
            }
        }

        if (version <= 0)
        {
            error = "segment-no-version";
            return false;
        }

        if (version > CurrentVersion)
        {
            error = "segment-unsupported-version";
            return false;
        }

        if (string.IsNullOrEmpty(channel))
        {
            error = "segment-no-channel";
            return false;
        }

        if (events.Count > MaxEventCount)
        {
            error = "segment-too-many-events";
            return false;
        }

        segment = new JournalSegment(version, channel, events, heads, createdAt);
        return true;
    }

    /// <summary>Идентификаторы голов сегмента в виде строк.</summary>
    public IReadOnlyList<string> HeadIds()
        => Heads.Select(head => Encoding.UTF8.GetString(head)).ToList();
}

/// <summary>
/// Указатель на сегмент журнала: то, что публикуется в DHT (§5.5, §8.2).
/// По указателю пир знает, какой сегмент и с какими головами нужно докачать.
/// </summary>
public sealed record SegmentPointer(
    string Channel,
    string SegmentHash,
    string TorrentHash,
    IReadOnlyList<string> Heads,
    int EventCount,
    long SizeBytes,
    DateTimeOffset CreatedAt)
{
    /// <summary>Префикс ключа DHT для указателя на конкретный сегмент.</summary>
    public const string SegmentKeyPrefix = "roy-segment-v1/";

    /// <summary>Префикс ключа DHT для голов канала.</summary>
    public const string HeadsKeyPrefix = "roy-heads-v1/";

    /// <summary>Ключ DHT сегмента: по нему ищется содержимое.</summary>
    public static string SegmentKey(string hash) => SegmentKeyPrefix + hash;

    /// <summary>Ключ DHT голов канала: по нему находится актуальный сегмент.</summary>
    public static string HeadsKey(string channelId) => HeadsKeyPrefix + channelId;

    /// <summary>Канонические байты указателя.</summary>
    public byte[] Encode()
        => Cbor.EncodeMap(
        [
            new KeyValuePair<string, Action<CborWriter>>("channel", writer => writer.WriteText(Channel)),
            new KeyValuePair<string, Action<CborWriter>>("hash", writer => writer.WriteText(SegmentHash)),
            new KeyValuePair<string, Action<CborWriter>>("torrent", writer => writer.WriteText(TorrentHash)),
            new KeyValuePair<string, Action<CborWriter>>("heads", writer =>
            {
                writer.WriteArrayHeader(Heads.Count);
                foreach (var head in Heads)
                {
                    writer.WriteText(head);
                }
            }),
            new KeyValuePair<string, Action<CborWriter>>("events", writer => writer.WriteUint((ulong)EventCount)),
            new KeyValuePair<string, Action<CborWriter>>("size", writer => writer.WriteUint((ulong)SizeBytes)),
            new KeyValuePair<string, Action<CborWriter>>("createdAt", writer => writer.WriteUint((ulong)CreatedAt.ToUnixTimeSeconds())),
        ]);

    /// <summary>Разбор указателя: значение в DHT не доверенное (§8.6).</summary>
    public static bool TryDecode(byte[] data, out SegmentPointer? pointer, out string? error)
    {
        pointer = null;
        error = null;

        if (!Cbor.TryDecode(data, out var value, out error))
        {
            return false;
        }

        if (value is not CborValue.Map map)
        {
            error = "pointer-not-map";
            return false;
        }

        string channel = string.Empty;
        string hash = string.Empty;
        string torrent = string.Empty;
        var heads = new List<string>();
        var events = 0;
        long size = 0;
        var createdAt = DateTimeOffset.UnixEpoch;

        foreach (var pair in map.Items)
        {
            if (pair.Key is not CborValue.Text name)
            {
                error = "pointer-bad-key";
                return false;
            }

            switch (name.Value)
            {
                case "channel":
                    if (pair.Value is not CborValue.Text channelText)
                    {
                        error = "pointer-bad-channel";
                        return false;
                    }

                    channel = channelText.Value;
                    break;

                case "hash":
                    if (pair.Value is not CborValue.Text hashText)
                    {
                        error = "pointer-bad-hash";
                        return false;
                    }

                    hash = hashText.Value;
                    break;

                case "torrent":
                    if (pair.Value is not CborValue.Text torrentText)
                    {
                        error = "pointer-bad-torrent";
                        return false;
                    }

                    torrent = torrentText.Value;
                    break;

                case "heads":
                    if (pair.Value is not CborValue.Array headItems)
                    {
                        error = "pointer-bad-heads";
                        return false;
                    }

                    foreach (var item in headItems.Items)
                    {
                        if (item is not CborValue.Text headText)
                        {
                            error = "pointer-bad-head";
                            return false;
                        }

                        heads.Add(headText.Value);
                    }

                    break;

                case "events":
                    if (pair.Value is not CborValue.Unsigned eventCount)
                    {
                        error = "pointer-bad-events";
                        return false;
                    }

                    events = (int)eventCount.Value;
                    break;

                case "size":
                    if (pair.Value is not CborValue.Unsigned sizeValue)
                    {
                        error = "pointer-bad-size";
                        return false;
                    }

                    size = (long)sizeValue.Value;
                    break;

                case "createdAt":
                    if (pair.Value is not CborValue.Unsigned createdNumber)
                    {
                        error = "pointer-bad-created-at";
                        return false;
                    }

                    if (!FileTimestamp.TryRead(createdNumber.Value, out createdAt))
                    {
                        error = "pointer-bad-created-at";
                        return false;
                    }

                    break;

                default:
                    break;
            }
        }

        if (string.IsNullOrEmpty(channel) || string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(torrent))
        {
            error = "pointer-incomplete";
            return false;
        }

        pointer = new SegmentPointer(channel, hash, torrent, heads, events, size, createdAt);
        return true;
    }
}

/// <summary>
/// Головы канала и указатели на актуальные сегменты: это значение публикуется
/// в DHT под ключом `roy-heads-v1/<канал>` (§5.11, §8.2, шаг 2).
/// По нему пир узнаёт, какие сегменты нужно докачать.
/// </summary>
public sealed record ChannelHeads(
    string Channel,
    IReadOnlyList<string> Heads,
    IReadOnlyList<SegmentPointer> Segments,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Префикс ключа DHT для голов канала.</summary>
    public const string HeadsKeyPrefix = "roy-heads-v1/";

    /// <summary>Ключ DHT голов канала.</summary>
    public static string HeadsKey(string channelId) => HeadsKeyPrefix + channelId;

    /// <summary>Канонические байты значения DHT.</summary>
    public byte[] Encode()
        => Cbor.EncodeMap(
        [
            new KeyValuePair<string, Action<CborWriter>>("channel", writer => writer.WriteText(Channel)),
            new KeyValuePair<string, Action<CborWriter>>("heads", writer =>
            {
                writer.WriteArrayHeader(Heads.Count);
                foreach (var head in Heads)
                {
                    writer.WriteText(head);
                }
            }),
            new KeyValuePair<string, Action<CborWriter>>("segments", writer =>
            {
                writer.WriteArrayHeader(Segments.Count);
                foreach (var segment in Segments)
                {
                    writer.WriteBytes(segment.Encode());
                }
            }),
            new KeyValuePair<string, Action<CborWriter>>("updatedAt", writer => writer.WriteUint((ulong)UpdatedAt.ToUnixTimeSeconds())),
        ]);

    /// <summary>Разбор значения DHT: содержимое недоверенное (§8.6).</summary>
    public static bool TryDecode(byte[] data, out ChannelHeads? heads, out string? error)
    {
        heads = null;
        error = null;

        if (!Cbor.TryDecode(data, out var value, out error))
        {
            return false;
        }

        if (value is not CborValue.Map map)
        {
            error = "heads-not-map";
            return false;
        }

        string channel = string.Empty;
        var headIds = new List<string>();
        var pointers = new List<SegmentPointer>();
        var updatedAt = DateTimeOffset.UnixEpoch;

        foreach (var pair in map.Items)
        {
            if (pair.Key is not CborValue.Text name)
            {
                error = "heads-bad-key";
                return false;
            }

            switch (name.Value)
            {
                case "channel":
                    if (pair.Value is not CborValue.Text channelText)
                    {
                        error = "heads-bad-channel";
                        return false;
                    }

                    channel = channelText.Value;
                    break;

                case "heads":
                    if (pair.Value is not CborValue.Array headItems)
                    {
                        error = "heads-bad-heads";
                        return false;
                    }

                    foreach (var item in headItems.Items)
                    {
                        if (item is not CborValue.Text headText)
                        {
                            error = "heads-bad-head";
                            return false;
                        }

                        headIds.Add(headText.Value);
                    }

                    break;

                case "segments":
                    if (pair.Value is not CborValue.Array segmentItems)
                    {
                        error = "heads-bad-segments";
                        return false;
                    }

                    foreach (var item in segmentItems.Items)
                    {
                        if (item is not CborValue.Bytes bytes)
                        {
                            error = "heads-bad-segment";
                            return false;
                        }

                        if (!SegmentPointer.TryDecode(bytes.Value, out var pointer, out error) || pointer is null)
                        {
                            error = "heads-bad-segment-pointer";
                            return false;
                        }

                        pointers.Add(pointer);
                    }

                    break;

                case "updatedAt":
                    if (pair.Value is not CborValue.Unsigned updatedNumber)
                    {
                        error = "heads-bad-updated-at";
                        return false;
                    }

                    if (!FileTimestamp.TryRead(updatedNumber.Value, out updatedAt))
                    {
                        error = "heads-bad-updated-at";
                        return false;
                    }

                    break;

                default:
                    break;
            }
        }

        if (string.IsNullOrEmpty(channel))
        {
            error = "heads-no-channel";
            return false;
        }

        heads = new ChannelHeads(channel, headIds, pointers, updatedAt);
        return true;
    }
}
