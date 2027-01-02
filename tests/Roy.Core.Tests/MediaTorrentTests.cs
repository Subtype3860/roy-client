using System.Security.Cryptography;
using System.Text;
using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Проверка целостности медиа: листья дерева Меркла по 16 КиБ (BEP 52), корневой хеш,
/// слой кусков и стандартная структура метаинфо торрента v2 (§4.4, AC-03).
/// </summary>
public sealed class MediaTorrentTests
{
    private const int PieceLength = 16 * 1024;

    [Fact]
    public void Листья_дерева_считаются_по_блокам_16_киб()
    {
        var data = Encoding.UTF8.GetBytes("Рой — децентрализованная лента. Проверка кусков.");

        var leaves = MediaPieceHasher.ComputeLeaves(data);

        Assert.Single(leaves);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(data)),
            Convert.ToHexString(leaves[0]));

        // Большой файл режется на блоки по 16 КиБ, последний блок может быть короче.
        var big = new byte[PieceLength * 2 + 17];
        Random.Shared.NextBytes(big);
        var bigLeaves = MediaPieceHasher.ComputeLeaves(big);
        Assert.Equal(3, bigLeaves.Count);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(big.AsSpan(0, PieceLength))),
            Convert.ToHexString(bigLeaves[0]));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(big.AsSpan(PieceLength * 2, 17))),
            Convert.ToHexString(bigLeaves[2]));
    }

    [Fact]
    public void Корневой_хеш_дерева_совпадает_с_независимым_подсчётом()
    {
        var leaves = new List<byte[]>
        {
            SHA256.HashData("a"u8),
            SHA256.HashData("b"u8),
            SHA256.HashData("c"u8),
            SHA256.HashData("d"u8),
        };

        // Независимый подсчёт: пара за парой, последний лист дополняется нулями.
        var expected = SHA256.HashData(
            SHA256.HashData(leaves[0].Concat(leaves[1]).ToArray())
                .Concat(SHA256.HashData(leaves[2].Concat(leaves[3]).ToArray()).ToArray())
                .ToArray());

        Assert.Equal(Convert.ToHexString(expected), Convert.ToHexString(MediaPieceHasher.ComputeRoot(leaves)));
    }

    [Fact]
    public void Метаинфо_v2_имеет_стандартную_структуру_bep_52()
    {
        var content = Encoding.UTF8.GetBytes("содержимое медиаобъекта для проверки");

        var result = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);

        Assert.Equal("photo-1.webp", result.Name);
        Assert.Single(result.Files);
        Assert.Equal(content.LongLength, result.Files[0].Size);

        // Корневой хеш файла совпадает с независимым подсчётом по листьям.
        var leaves = MediaPieceHasher.ComputeLeaves(content);
        Assert.Equal(
            Convert.ToHexString(MediaPieceHasher.ComputeRoot(leaves)),
            Convert.ToHexString(result.Files[0].PiecesRoot));

        // info: meta version, имя, длина куска и дерево файлов (BEP 52).
        var decoded = (SortedDictionary<string, object?>)Bencode.Decode(result.InfoBytes)!;
        Assert.Equal(2L, decoded["meta version"]);
        Assert.Equal("photo-1.webp", Encoding.UTF8.GetString((byte[])decoded["name"]!));
        Assert.Equal((long)PieceLength, decoded["piece length"]);

        var tree = (SortedDictionary<string, object?>)decoded["file tree"]!;
        var node = (SortedDictionary<string, object?>)tree["photo-1.webp"]!;
        var leaf = (SortedDictionary<string, object?>)node[""]!;
        Assert.Equal(content.LongLength, leaf["length"]);
        Assert.Equal(
            Convert.ToHexString(result.Files[0].PiecesRoot),
            Convert.ToHexString((byte[])leaf["pieces root"]!));

        // infohash — SHA-256 от bencode-представления info.
        var expectedInfohash = Convert.ToHexString(SHA256.HashData(result.InfoBytes)).ToLowerInvariant();
        Assert.Equal(expectedInfohash, result.Infohash);
        Assert.StartsWith("d", Encoding.ASCII.GetString(result.InfoBytes), StringComparison.Ordinal);
    }

    [Fact]
    public void Слой_кусков_покрывает_файл_и_совпадает_с_хешем_куска()
    {
        var content = new byte[PieceLength * 2 + 1000];
        Random.Shared.NextBytes(content);

        var result = TorrentMetainfoBuilder.Build("video.webm", [("video.webm", content)], PieceLength);

        // Слой описывает каждый кусок файла (BEP 52, piece layers).
        Assert.Equal(3, result.Files[0].Pieces.Count);

        var second = content.AsSpan(PieceLength, PieceLength).ToArray();
        Assert.Equal(
            Convert.ToHexString(result.Files[0].Pieces[1]),
            Convert.ToHexString(MediaPieceHasher.ComputeChunkHash(second, PieceLength)));

        // Файл, не превышающий размер куска, слоя не имеет — его целостность проверяется по SHA-256.
        var small = TorrentMetainfoBuilder.Build("small.webp", [("small.webp", new byte[100])], PieceLength);
        Assert.Empty(small.Files[0].Pieces);
    }

    [Fact]
    public void Некорректная_длина_куска_отклоняется()
    {
        var file = ("a.webp", new byte[10]);

        // BEP 52: длина куска — степень двойки и не меньше 16 КиБ.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => TorrentMetainfoBuilder.Build("a", [file], 8 * 1024));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => TorrentMetainfoBuilder.Build("a", [file], 24 * 1024));
    }

    [Fact]
    public void Слишком_много_файлов_и_длинное_имя_отклоняются()
    {
        var files = Enumerable.Range(0, 33).Select(i => ($"file-{i}.webp", Array.Empty<byte>())).ToArray();

        Assert.Throws<ArgumentException>(() => TorrentMetainfoBuilder.Build("many", files, PieceLength));

        var longName = new string('x', 256);
        Assert.Throws<ArgumentException>(() => TorrentMetainfoBuilder.Build("long", [(longName, Array.Empty<byte>())], PieceLength));

        // Глубина пути больше 4 (§4.4).
        Assert.Throws<ArgumentException>(
            () => TorrentMetainfoBuilder.Build("deep", [("a/b/c/d/e.webp", Array.Empty<byte>())], PieceLength));

        // Имя файла не должно выводить файл за пределы каталога раздачи (AC-13):
        // разделитель пути и служебные символы отвергаются на всех ОС одинаково.
        Assert.Throws<ArgumentException>(
            () => TorrentMetainfoBuilder.Build("win", [("..\\..\\evil.webp", Array.Empty<byte>())], PieceLength));
        Assert.Throws<ArgumentException>(
            () => TorrentMetainfoBuilder.Build("drive", [("c:evil.webp", Array.Empty<byte>())], PieceLength));
        Assert.Throws<ArgumentException>(
            () => TorrentMetainfoBuilder.Build("dot", [("./evil.webp", Array.Empty<byte>())], PieceLength));
    }

    [Fact]
    public void Пустой_медиаобъект_отклоняется()
    {
        Assert.Throws<ArgumentException>(() => TorrentMetainfoBuilder.Build("empty", [], PieceLength));
    }
}
