using Roy.Core.Media;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Описание раздачи медиаобъекта (§5.7, §4.2): инфохэш торрента v2, длина куска
/// и корневые хеши. Считается тем же кодом, что и при публикации, — расхождение
/// невозможно: инфохэш считается один раз для всех участников.
/// </summary>
public static class MediaShareDescription
{
    /// <summary>Описывает раздачу готового файла: метаинфо торрента v2 (BEP 52).</summary>
    public static TorrentMetainfo Describe(
        byte[] content,
        string name = "photo-1.webp",
        int pieceLength = MediaLimits.DefaultPieceLength)
    {
        var torrent = TorrentMetainfoBuilder.Build(name, [(name, content)], pieceLength);

        return new TorrentMetainfo(
            ProtocolVersion.Current,
            torrent.Name,
            torrent.Infohash,
            torrent.PieceLength,
            torrent.RootHash,
            torrent.Files.Select(f => new TorrentFileEntry(
                f.Name,
                f.Size,
                Convert.ToHexString(f.PiecesRoot).ToLowerInvariant(),
                Convert.ToBase64String(f.Pieces.SelectMany(p => p).ToArray()))).ToArray());
    }
}
