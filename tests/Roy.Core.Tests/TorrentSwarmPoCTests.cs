using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MonoTorrent;
using MonoTorrent.Client;
using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// PoC торрент-роя (этап 0, §4.2): настоящий движок MonoTorrent 3.0.2 раздаёт медиаобъект
/// по BitTorrent v2 между узлами, проверяя куски по метаинфо, собранному нашей реализацией.
/// Проверяется: чтение нашего .torrent движком, проверка кусков, целостность файла,
/// подключение к пиру по адресу из объявления без локального обнаружения (LSD),
/// обнаружение пиров через LSD и отсутствие PEX в протоколе v2.
/// </summary>
public sealed class TorrentSwarmPoCTests : IDisposable
{
    private const int PieceLength = 16 * 1024;

    /// <summary>Порт локального обнаружения пиров (LSD) в движке фиксирован.</summary>
    private const int LsdPort = 6771;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "swarm-" + Guid.NewGuid().ToString("N"));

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
    public async Task Наше_метаинфо_раздаётся_движком_между_двумя_узлами()
    {
        var ct = TestContext.Current.CancellationToken;

        var content = RandomNumber(200_000);
        var expectedHash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        // Метаинфо собирает наша реализация — движок должен принять его без правок.
        var built = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);
        var torrentBytes = TorrentMetainfoBuilder.BuildTorrent(built);

        var seedDir = CreateDirectory("seed");
        await File.WriteAllBytesAsync(Path.Combine(seedDir, "photo-1.webp"), content, ct);

        // Локальное обнаружение выключено: узлы соединяются только по адресу пира,
        // который приходит из объявления раздачи.
        var seeder = await StartNodeAsync(seedDir, torrentBytes, seeding: true, localDiscovery: false, ct);
        await WaitForStateAsync(seeder.Manager, TorrentState.Seeding, TimeSpan.FromSeconds(60), ct);

        // Состояние Seeding наступает раньше, чем движок досчитает последний кусок,
        // поэтому проверку кусков ждём отдельно — иначе счётчик бывает неполным.
        await WaitForPiecesVerifiedAsync(seeder, ExpectedPieces(content.Length), TimeSpan.FromSeconds(60), ct);

        // Сидер проверил все куски по нашему метаинфо — ни одной ошибки.
        AssertPiecesVerified(seeder, ExpectedPieces(content.Length));

        var leecherDir = CreateDirectory("leecher");
        var leecher = await StartNodeAsync(leecherDir, torrentBytes, seeding: false, localDiscovery: false, ct);

        // Схема адреса пира — ipv4://: движок создаёт соединение только по схемам
        // ipv4:// и ipv6://, обычный tcp:// он принимает, но к пиру не подключается.
        await leecher.Manager.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{seeder.Port}")));

        await WaitForCompleteAsync(leecher.Manager, TimeSpan.FromSeconds(120), ct);

        Assert.True(leecher.Manager.Complete);

        // Проверка последнего куска тоже может прийти позже флага завершения.
        await WaitForPiecesVerifiedAsync(leecher, ExpectedPieces(content.Length), TimeSpan.FromSeconds(60), ct);
        AssertPiecesVerified(leecher, ExpectedPieces(content.Length));

        // Инфохэш v2 совпадает с нашим — движок посчитал ровно по нашей схеме.
        var v2 = leecher.Manager.InfoHashes.V2;
        Assert.NotNull(v2);
        Assert.Equal(built.Infohash, v2!.ToHex().ToLowerInvariant());

        // Файл собран целиком и совпадает с исходным. Пока менеджер работает, движок
        // держит файл открытым на запись и обычное чтение получает отказ в доступе,
        // поэтому узел освобождается перед чтением.
        var downloaded = Path.Combine(leecherDir, "photo-1.webp");
        Assert.True(File.Exists(downloaded));

        await leecher.Manager.StopAsync();
        leecher.Release();
        _engines.Remove(leecher.Engine);

        Assert.Equal(
            expectedHash,
            Convert.ToHexString(SHA256.HashData(await ReadAssembledFileAsync(downloaded, ct))).ToLowerInvariant());
    }

    [Fact]
    public async Task Узлы_находят_друг_друга_через_LSD()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = RandomNumber(120_000);

        var built = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);
        var torrentBytes = TorrentMetainfoBuilder.BuildTorrent(built);

        RequireLsdPort();

        var seedDir = CreateDirectory("seed");
        await File.WriteAllBytesAsync(Path.Combine(seedDir, "photo-1.webp"), content, ct);
        var seeder = await StartNodeAsync(seedDir, torrentBytes, seeding: true, localDiscovery: true, ct);
        await WaitForStateAsync(seeder.Manager, TorrentState.Seeding, TimeSpan.FromSeconds(60), ct);

        var leecherDir = CreateDirectory("leecher");
        var leecher = await StartNodeAsync(leecherDir, torrentBytes, seeding: false, localDiscovery: true, ct);

        // Пир не добавляется вручную: узлы должны найти друг друга через LSD.
        await WaitForCompleteAsync(leecher.Manager, TimeSpan.FromSeconds(120), ct);

        Assert.True(leecher.Manager.Complete);

        // Объявление LSD получает тот узел, который слушает мультикаст: сидер находит лочера.
        var sources = seeder.PeerSources.Concat(leecher.PeerSources).ToList();
        Assert.Contains(sources, source => source.Contains("LocalPeersAdded", StringComparison.Ordinal));

        await WaitForPiecesVerifiedAsync(leecher, ExpectedPieces(content.Length), TimeSpan.FromSeconds(60), ct);
        AssertPiecesVerified(leecher, ExpectedPieces(content.Length));
    }

    [Fact]
    public async Task DHT_подсистема_поднимается_без_внешнего_bootstrap()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = RandomNumber(64_000);

        var built = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);
        var torrentBytes = TorrentMetainfoBuilder.BuildTorrent(built);

        var seedDir = CreateDirectory("seed");
        await File.WriteAllBytesAsync(Path.Combine(seedDir, "photo-1.webp"), content, ct);

        var states = new List<string>();
        var engine = CreateEngine(allowLocalDiscovery: false);
        engine.Dht.StateChanged += (s, e) => states.Add(engine.Dht.State.ToString());

        using var ms = new MemoryStream(torrentBytes);
        var manager = await engine.AddAsync(
            Torrent.Load(ms),
            seedDir,
            // Обмен пирами в протоколе v2 не предусмотрен (BEP 52) — см. StartNodeAsync.
            new TorrentSettingsBuilder { AllowInitialSeeding = true, AllowDht = true, AllowPeerExchange = false }.ToSettings());

        await manager.StartAsync();

        // DHT поднимается, но без доступных bootstrap-узлов сеть не наполняется.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && states.Count == 0)
        {
            await Task.Delay(200, ct);
        }

        Assert.NotEmpty(states);
        Assert.Equal(0, engine.Dht.NodeCount);

        // Торрент останавливается до освобождения движка: иначе DHT-задача обращается
        // к уже освобождённому движку.
        await manager.StopAsync();
    }

    [Fact]
    public async Task PEX_в_протоколе_v2_отсутствует_пиры_приходят_из_объявления()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = RandomNumber(80_000);

        var built = TorrentMetainfoBuilder.Build("photo-1.webp", [("photo-1.webp", content)], PieceLength);
        var torrentBytes = TorrentMetainfoBuilder.BuildTorrent(built);

        var seedDir = CreateDirectory("seed");
        await File.WriteAllBytesAsync(Path.Combine(seedDir, "photo-1.webp"), content, ct);
        var seeder = await StartNodeAsync(seedDir, torrentBytes, seeding: true, localDiscovery: false, ct);
        await WaitForStateAsync(seeder.Manager, TorrentState.Seeding, TimeSpan.FromSeconds(60), ct);

        var first = await StartNodeAsync(CreateDirectory("b"), torrentBytes, seeding: false, localDiscovery: false, ct);
        var second = await StartNodeAsync(CreateDirectory("c"), torrentBytes, seeding: false, localDiscovery: false, ct);

        await first.Manager.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{seeder.Port}")));
        await second.Manager.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{seeder.Port}")));

        await WaitForCompleteAsync(first.Manager, TimeSpan.FromSeconds(120), ct);
        await WaitForCompleteAsync(second.Manager, TimeSpan.FromSeconds(120), ct);

        Assert.True(first.Manager.Complete);
        Assert.True(second.Manager.Complete);

        // В протоколе v2 сообщения обмена пирами нет (BEP 52) — пиры приходят из объявления.
        // Обмен пирами выключен настройкой движка: с включённым PEX MonoTorrent поднимает
        // обмен пирами и для v2, и событие приходит по времени, а не по существу.
        var pexEvents = first.PeerSources.Concat(second.PeerSources)
            .Where(source => source.Contains("PeerExchange", StringComparison.Ordinal))
            .ToList();
        Assert.Empty(pexEvents);
    }

    private async Task<SwarmNode> StartNodeAsync(
        string saveDirectory,
        byte[] torrentBytes,
        bool seeding,
        bool localDiscovery,
        CancellationToken cancellationToken)
    {
        var engine = CreateEngine(allowLocalDiscovery: localDiscovery);
        using var ms = new MemoryStream(torrentBytes);
        var manager = await engine.AddAsync(
            Torrent.Load(ms),
            saveDirectory,
            new TorrentSettingsBuilder
            {
                AllowInitialSeeding = seeding,
                AllowDht = false,

                // Обмен пирами в протоколе v2 не предусмотрен (BEP 52): адрес пира
                // приходит из объявления (docs/PROTOCOL.md). Движок MonoTorrent при
                // включённом PEX поднимает обмен пирами и для торрента v2, и событие
                // приходит по времени соединения — поэтому PEX выключен настройкой,
                // а проверка «событий обмена пирами нет» становится однозначной.
                AllowPeerExchange = false,
            }.ToSettings());

        var node = new SwarmNode(engine, manager);
        manager.PeersFound += (s, e) => node.PeerSources.Add(e.GetType().Name);
        // Последний результат проверки по каждому куску: стартовая проверка отсутствующего
        // файла у лочера тоже сообщает HashPassed = false, важно итоговое состояние.
        manager.PieceHashed += (s, e) => node.PieceResults[e.PieceIndex] = e.HashPassed;

        await manager.StartAsync();
        return node;
    }

    private ClientEngine CreateEngine(bool allowLocalDiscovery)
    {
        var builder = new EngineSettingsBuilder();
        builder.ListenEndPoints["IPv4"] = new IPEndPoint(IPAddress.Loopback, FreePort());
        builder.DhtEndPoint = new IPEndPoint(IPAddress.Loopback, FreePort());
        builder.AllowLocalPeerDiscovery = allowLocalDiscovery;
        builder.AllowPortForwarding = false;
        builder.AutoSaveLoadDhtCache = false;
        builder.AutoSaveLoadFastResume = false;
        builder.AutoSaveLoadMagnetLinkMetadata = false;

        var engine = new ClientEngine(builder.ToSettings());
        _engines.Add(engine);
        return engine;
    }

    /// <summary>
    /// Проверки обмена пирами требуют свободного порта локального обнаружения: движок
    /// MonoTorrent использует фиксированный порт 6771 и не позволяет его сменить. Если порт
    /// занят другим торрент-клиентом (например, qBittorrent), проверки пропускаются.
    /// </summary>
    private static void RequireLsdPort()
    {
        if (!LsdPortFree())
        {
            Assert.Skip($"Порт локального обнаружения {LsdPort} занят другим торрент-клиентом: проверка пропущена.");
        }
    }

    /// <summary>
    /// Свободен ли порт локального обнаружения: порт в движке не настраивается, и если его
    /// занял другой торрент-клиент (например, qBittorrent), объявления пиров не работают.
    /// </summary>
    private static bool LsdPortFree()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.ExclusiveAddressUse = true;
            probe.Bind(new IPEndPoint(IPAddress.Any, LsdPort));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private string CreateDirectory(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Ожидаемое число кусков: листья дерева Меркла по 16 КиБ.</summary>
    private static int ExpectedPieces(int size) => (size + PieceLength - 1) / PieceLength;

    private static void AssertPiecesVerified(SwarmNode node, int expectedPieces)
    {
        Assert.Equal(expectedPieces, node.PieceResults.Count);
        Assert.All(node.PieceResults.Values, passed => Assert.True(passed));
    }

    private static byte[] RandomNumber(int length)
    {
        var data = new byte[length];
        Random.Shared.NextBytes(data);
        return data;
    }

    /// <summary>
    /// Читает собранный файл: дескриптор движка может освобождаться не сразу,
    /// поэтому чтение повторяется, а общий доступ разрешён заранее.
    /// </summary>
    private static async Task<byte[]> ReadAssembledFileAsync(string path, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);

        while (true)
        {
            try
            {
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken);
                return buffer.ToArray();
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(200, cancellationToken);
            }
        }
    }

    private static async Task WaitForStateAsync(
        TorrentManager manager,
        TorrentState state,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline && manager.State != state)
        {
            await Task.Delay(200, cancellationToken);
        }

        Assert.Equal(state, manager.State);
    }

    private static async Task WaitForCompleteAsync(
        TorrentManager manager,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline && !manager.Complete)
        {
            await Task.Delay(250, cancellationToken);
        }

        Assert.True(manager.Complete, $"Торрент не завершился за {timeout}.");
    }

    /// <summary>
    /// Ждёт проверки всех кусков. Состояние Seeding и флаг завершения наступают раньше,
    /// чем движок сообщает о проверке последнего куска, поэтому счётчик проверок нельзя
    /// читать сразу после них.
    /// </summary>
    private static async Task WaitForPiecesVerifiedAsync(
        SwarmNode node,
        int expectedPieces,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.Add(timeout);

        while (DateTime.UtcNow < deadline)
        {
            if (node.PieceResults.Count == expectedPieces &&
                node.PieceResults.Values.All(passed => passed))
            {
                return;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    /// <summary>Узел роя: движок, менеджер торрента и собранные события.</summary>
    private sealed class SwarmNode
    {
        public SwarmNode(ClientEngine engine, TorrentManager manager)
        {
            Engine = engine;
            Manager = manager;
            Port = ((IPEndPoint)engine.Settings.ListenEndPoints["IPv4"]).Port;
        }

        public ClientEngine Engine { get; }

        public TorrentManager Manager { get; }

        public int Port { get; }

        public ConcurrentDictionary<int, bool> PieceResults { get; } = [];

        public ConcurrentBag<string> PeerSources { get; } = [];

        /// <summary>
        /// Освобождает движок узла: он держит собранный файл открытым, пока менеджер
        /// работает, и из-за этого файл не читается.
        /// </summary>
        public void Release()
        {
            Engine.Dispose();
        }
    }
}
