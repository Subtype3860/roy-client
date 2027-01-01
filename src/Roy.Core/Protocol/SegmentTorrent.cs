using Roy.Core.Media;

namespace Roy.Core.Protocol;

/// <summary>
/// Упаковка сегмента журнала в торрент v2 (BEP 52, §5.11): контейнер CBOR
/// становится единственным файлом раздачи. Инфохэш служит идентификатором
/// сегмента в сети: содержимое принимается, только когда оно действительно
/// упаковано в заявленный торрент.
/// </summary>
public static class SegmentTorrent
{
    /// <summary>Имя файла сегмента внутри торрента.</summary>
    public const string SegmentFileName = "segment.cbor";

    /// <summary>Длина куска: сегмент меньше 256 КБ, поэтому кусков один.</summary>
    public const int PieceLength = 16 * 1024;

    /// <summary>Упаковывает сегмент в торрент v2.</summary>
    public static SegmentTorrentPack Pack(JournalSegment segment) => Pack(segment.Encode());

    /// <summary>Упаковывает содержимое сегмента в торрент v2.</summary>
    public static SegmentTorrentPack Pack(byte[] content)
    {
        var name = TorrentName(Hashing.Sha256Hex(content));
        var result = TorrentMetainfoBuilder.Build(name, [(SegmentFileName, content)], PieceLength);

        return new SegmentTorrentPack(
            result.Infohash,
            TorrentMetainfoBuilder.BuildTorrent(result),
            content.LongLength);
    }

    /// <summary>
    /// Проверяет содержимое сегмента по инфохэшу: контейнер не доверенный,
    /// поэтому сначала сверяется упаковка, и только потом разбираются события.
    /// </summary>
    public static bool TryVerify(byte[] content, string infohash, out string? error)
    {
        if (string.IsNullOrEmpty(infohash))
        {
            error = "segment-no-torrent-hash";
            return false;
        }

        var pack = Pack(content);

        if (!string.Equals(pack.Infohash, infohash, StringComparison.OrdinalIgnoreCase))
        {
            error = "segment-torrent-hash-mismatch";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Имя раздачи производное от содержимого: у всех пиров одинаковое,
    /// поэтому инфохэш сегмента совпадает на разных устройствах.
    /// </summary>
    private static string TorrentName(string contentHash) => "roy-segment-" + contentHash[..16];
}

/// <summary>Упакованный сегмент: инфохэш, файл торрента и размер содержимого.</summary>
public sealed record SegmentTorrentPack(string Infohash, byte[] Torrent, long SizeBytes);
