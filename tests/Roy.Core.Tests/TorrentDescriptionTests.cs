using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Client;
using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Описание раздачи из подписанного события (§4.2): .torrent, собранный из медиаинфо,
/// совпадает с торрентом публикации, а пир из объявления раздачи подключается
/// по адресу ip:port без локального обнаружения (LSD).
/// </summary>
public sealed class TorrentDescriptionTests : IDisposable
{
    private const int PieceLength = 16 * 1024;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "desc-" + Guid.NewGuid().ToString("N"));

    private readonly List<ClientEngine> _engines = [];

    public void Dispose()
    {
        foreach (var engine in _engines)
        {
            engine.Dispose();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Торрент_из_описания_совпадает_с_торрентом_публикации()
    {
        var content = RandomNumber(200_000);
        var built = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);
        var metainfo = Describe(built);

        Assert.Equal(built.Infohash, metainfo.Infohash);
        Assert.Equal(TorrentMetainfoBuilder.BuildTorrent(built), TorrentMetainfoBuilder.BuildTorrent(metainfo));
    }

    [Fact]
    public async Task Явный_пир_подключается_без_LSD()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = RandomNumber(200_000);
        var built = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);
        var metainfo = Describe(built);
        var torrentBytes = TorrentMetainfoBuilder.BuildTorrent(metainfo);

        var seedDir = Path.Combine(_root, "seed-a");
        Directory.CreateDirectory(seedDir);
        await File.WriteAllBytesAsync(Path.Combine(seedDir, "photo-1.webp"), content, ct);

        var (seeder, seederPort, _) = await StartAsync(seedDir, torrentBytes, seeding: true, localDiscovery: false, ct);
        await WaitForAsync(() => seeder.State == TorrentState.Seeding, TimeSpan.FromSeconds(30), ct);

        var leecherDir = Path.Combine(_root, "leecher-a");
        Directory.CreateDirectory(leecherDir);
        var (leecher, _, _) = await StartAsync(leecherDir, torrentBytes, seeding: false, localDiscovery: false, ct);

        var failures = new List<string>();
        leecher.ConnectionAttemptFailed += (s, e) =>
        {
            lock (failures)
            {
                failures.Add(e.ToString() ?? "?");
            }
        };

        // Адрес пира приходит из объявления раздачи в виде "ip:port". Движок создаёт
        // соединение только по схемам ipv4:// и ipv6:// — обычный tcp:// он принимает,
        // но к пиру не подключается.
        var uri = new Uri($"ipv4://127.0.0.1:{seederPort}");

        var added = await leecher.AddPeerAsync(new PeerInfo(uri));
        Assert.True(added);

        var connected = await WaitForAsync(() => leecher.OpenConnections > 0, TimeSpan.FromSeconds(20), ct);
        Assert.True(connected, $"Пир не подключился, ошибки: {string.Join("; ", failures)}");

        var complete = await WaitForAsync(() => leecher.Complete, TimeSpan.FromSeconds(30), ct);
        Assert.True(complete, $"Файл не передан: готово {leecher.Progress:P0}.");
    }

    private async Task<(TorrentManager Manager, int Port, MonoTorrent.BEncoding.BEncodedString PeerId)> StartAsync(
        string directory,
        byte[] torrentBytes,
        bool seeding,
        bool localDiscovery,
        CancellationToken cancellationToken)
    {
        var builder = new EngineSettingsBuilder();
        builder.ListenEndPoints["IPv4"] = new IPEndPoint(IPAddress.Loopback, FreePort());
        builder.DhtEndPoint = new IPEndPoint(IPAddress.Loopback, FreePort());
        builder.AllowLocalPeerDiscovery = localDiscovery;
        builder.AllowPortForwarding = false;
        builder.AutoSaveLoadDhtCache = false;
        builder.AutoSaveLoadFastResume = false;
        builder.AutoSaveLoadMagnetLinkMetadata = false;

        var engine = new ClientEngine(builder.ToSettings());
        _engines.Add(engine);

        using var stream = new MemoryStream(torrentBytes);
        var manager = await engine.AddAsync(
            Torrent.Load(stream),
            directory,
            new TorrentSettingsBuilder
            {
                AllowInitialSeeding = seeding,
                AllowDht = false,
                AllowPeerExchange = false,
            }.ToSettings());

        await manager.StartAsync();
        return (manager, ((IPEndPoint)engine.Settings.ListenEndPoints["IPv4"]).Port, engine.PeerId);
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (condition())
            {
                return true;
            }

            await Task.Delay(100, cancellationToken);
        }

        return condition();
    }

    /// <summary>Описание раздачи из результата сборки — так оно приходит в подписанном событии.</summary>
    private static TorrentMetainfo Describe(TorrentBuildResult built) => new(
        2,
        built.Name,
        built.Infohash,
        built.PieceLength,
        built.RootHash,
        built.Files.Select(f => new TorrentFileEntry(
            f.Name,
            f.Size,
            Convert.ToHexString(f.PiecesRoot).ToLowerInvariant(),
            Convert.ToBase64String(f.Pieces.SelectMany(p => p).ToArray()))).ToArray());

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static byte[] RandomNumber(int length)
    {
        var data = new byte[length];
        Random.Shared.NextBytes(data);
        return data;
    }
}
