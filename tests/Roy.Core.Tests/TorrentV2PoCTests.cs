using System.Security.Cryptography;
using System.Text;
using MonoTorrent;
using MonoTorrent.BEncoding;
using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// PoC профиля раздачи (§4.2): проверка поддержки BitTorrent v2 (BEP 52) движком MonoTorrent
/// и сверка нашей схемы медиаинфо с эталонной реализацией.
/// Решение PoC: базовый профиль — BitTorrent v2 с piece-level SHA-256; резервный вариант
/// (гибрид v1+v2 или проверка полного файла по SHA-256) не требуется.
/// </summary>
public sealed class TorrentV2PoCTests : IDisposable
{
    private const int PieceLength = 16 * 1024;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "torrent-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(17)]
    public void Корневой_хеш_совпадает_с_эталоном_MonoTorrent(int pieceCount)
    {
        var random = new Random(pieceCount);
        var pieces = new List<byte[]>();

        for (var i = 0; i < pieceCount; i++)
        {
            var buffer = new byte[32];
            random.NextBytes(buffer);
            pieces.Add(SHA256.HashData(buffer));
        }

        var layer = new byte[pieceCount * 32];
        for (var i = 0; i < pieceCount; i++)
        {
            pieces[i].CopyTo(layer, i * 32);
        }

        // Эталон: дерево кусков MonoTorrent (BEP 52).
        var reference = ReadOnlyMerkleTree.FromLayer(PieceLength, layer).Root.AsMemory().ToArray();

        Assert.Equal(
            Convert.ToHexString(reference),
            Convert.ToHexString(MediaPieceHasher.ComputeRoot(pieces)));
    }

    [Fact]
    public async Task Движок_создаёт_торрент_второй_версии()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = CreateFile("photo-1.webp", CreateContent(70_000));

        var creator = new TorrentCreator(TorrentType.V2Only) { PieceLength = PieceLength };
        using var stream = new MemoryStream();
        await creator.CreateAsync(new TorrentFileSource(path), stream, ct);

        // Вторая версия протокола торрента: «meta version» = 2, дерево файлов и слой кусков.
        var decoded = (SortedDictionary<string, object?>)Bencode.Decode(stream.ToArray())!;
        var info = (SortedDictionary<string, object?>)decoded["info"]!;

        Assert.Equal(2L, info["meta version"]);
        Assert.True(info.ContainsKey("file tree"));
        Assert.True(decoded.ContainsKey("piece layers"));

        // Движок видит файл и его корневой хеш.
        stream.Position = 0;
        var torrent = Torrent.Load(stream);
        Assert.Single(torrent.Files);
        Assert.Equal(70_000, torrent.Files[0].Length);
        Assert.False(torrent.InfoHashes.IsHybrid);
    }

    [Fact]
    public void Наш_метаинфо_читается_движком_как_торрент_v2()
    {
        var content = CreateContent(70_000);

        var built = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);
        var torrentBytes = TorrentMetainfoBuilder.BuildTorrent(built);

        using var stream = new MemoryStream(torrentBytes);
        var torrent = Torrent.Load(stream);

        // Инфохэш v2 — SHA-256 от bencode-представления info: движок считает ровно так же.
        var v2 = torrent.InfoHashes.V2;
        Assert.NotNull(v2);
        Assert.False(torrent.InfoHashes.IsHybrid);
        Assert.Equal(built.Infohash, v2!.ToHex().ToLowerInvariant());

        // Корневой хеш файла совпадает с корнем дерева Меркла по 16 КиБ.
        Assert.Single(torrent.Files);
        Assert.Equal(
            Convert.ToHexString(built.Files[0].PiecesRoot).ToLowerInvariant(),
            Convert.ToHexString(torrent.Files[0].PiecesRoot.Span).ToLowerInvariant());
        Assert.Equal(
            Convert.ToHexString(MediaPieceHasher.ComputeFileRoot(content)).ToLowerInvariant(),
            Convert.ToHexString(torrent.Files[0].PiecesRoot.Span).ToLowerInvariant());
    }

    [Fact]
    public async Task Инфохэш_совпадает_с_эталоном_MonoTorrent()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = CreateContent(70_000);
        var path = CreateFile("photo-1.webp", content);

        // Эталон: торрент второй версии от движка для того же файла.
        var creator = new TorrentCreator(TorrentType.V2Only) { PieceLength = PieceLength };
        using var stream = new MemoryStream();
        await creator.CreateAsync(new TorrentFileSource(path), stream, ct);
        stream.Position = 0;
        var reference = Torrent.Load(stream);

        // Наша сборка медиаинфо для того же файла.
        var built = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);

        var referenceV2 = reference.InfoHashes.V2;
        Assert.NotNull(referenceV2);
        Assert.Equal(built.Infohash, referenceV2!.ToHex().ToLowerInvariant());
    }

    [Fact]
    public void Наш_инфо_хеш_считается_по_тому_же_правилу()
    {
        var content = Encoding.UTF8.GetBytes("медиаобъект для проверки info-хеша");

        var built = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);

        // info-хеш — SHA-256 от bencode-представления info, как и в протоколе торрента.
        var expected = Convert.ToHexString(SHA256.HashData(built.InfoBytes)).ToLowerInvariant();
        Assert.Equal(expected, built.Infohash);
    }

    private static byte[] CreateContent(int length)
    {
        var content = new byte[length];
        Random.Shared.NextBytes(content);
        return content;
    }

    private string CreateFile(string name, byte[] content)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, content);
        return path;
    }
}
