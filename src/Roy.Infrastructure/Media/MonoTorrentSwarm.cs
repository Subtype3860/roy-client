using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using MonoTorrent;
using MonoTorrent.Client;
using Roy.Application.Abstractions;
using Roy.Core.Media;

namespace Roy.Infrastructure.Media;

/// <summary>
/// Рой BitTorrent v2 на движке MonoTorrent 3.0.2 (§4.2, §8.5): медиаобъекты
/// раздаются и принимаются протоколом BEP 52 напрямую между пирами, а сеть
/// libp2p несёт только объявление раздачи и адрес пира.
/// </summary>
/// <remarks>
/// У каждой раздачи свой рабочий каталог: движок держит файл открытым и проверяет
/// его по корням Меркла, поэтому читать копию кэша из-под работающего торента нельзя.
/// Каноническая копия остаётся в медиакэше — её читает плеер и по ней считается квота (MD-05).
/// </remarks>
public sealed class MonoTorrentSwarm : ITorrentSwarm, IDisposable
{
    /// <summary>Сколько ждём, пока раздающий встанет в режим сидирования.</summary>
    private static readonly TimeSpan SeedTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Сколько ждём завершения загрузки файла из роя.</summary>
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(10);

    private readonly string _root;
    private readonly string _advertisedHost;
    private readonly object _gate = new();
    private readonly Dictionary<string, SwarmTorrent> _torrents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _peers = new(StringComparer.Ordinal);

    /// <summary>Раздачи, которые узел действительно сидирует: по ним идёт ответ на запрос.</summary>
    private readonly HashSet<string> _seeded = new(StringComparer.Ordinal);

    private ClientEngine? _engine;
    private int _port;
    private bool _disposed;

    /// <summary>
    /// <paramref name="root"/> — рабочий каталог роя в приватных данных приложения.
    /// <paramref name="advertisedHost"/> — адрес, который объявляется пирам;
    /// по умолчанию берётся адрес в локальной сети, иначе — loopback.
    /// </summary>
    public MonoTorrentSwarm(string root, string? advertisedHost = null)
    {
        _root = root;
        _advertisedHost = string.IsNullOrWhiteSpace(advertisedHost) ? LocalHost() : advertisedHost;
        Directory.CreateDirectory(_root);
        EnsureEngine();
    }

    public bool IsAvailable => _engine is { Disposed: false };

    public string ListenAddress => $"{_advertisedHost}:{_port}";

    /// <summary>
    /// Автор: файл встаёт в раздачу, а пиры получают адрес, по которому к нему идут.
    /// Движок проверяет файл по описанию раздачи — несовпадение корневых хешей
    /// означает отказ, а не «раздачу мусора» (AC-03).
    /// </summary>
    public async Task<TorrentSeedResult> SeedAsync(
        TorrentMetainfo metainfo,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        var file = metainfo.Files.FirstOrDefault();
        if (file is null)
        {
            return new TorrentSeedResult(false, "Описание раздачи не содержит файла.", null);
        }

        byte[] torrentBytes;
        try
        {
            torrentBytes = TorrentMetainfoBuilder.BuildTorrent(metainfo);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FormatException)
        {
            return new TorrentSeedResult(false, "Описание раздачи неверно: " + ex.Message, null);
        }

        var engine = EnsureEngine();
        if (engine is null)
        {
            return new TorrentSeedResult(false, "Рой BitTorrent недоступен.", null);
        }

        var directory = TorrentDirectory(metainfo.Infohash);
        Directory.CreateDirectory(directory);

        try
        {
            // Файл раскладывается в рабочий каталог роя: движок держит его открытым
            // и проверяет по нашему описанию, а кэш хранит свою копию (MD-05).
            WriteAtomic(Path.Combine(directory, file.Name), content);

            await StopTorrentAsync(metainfo.Infohash).ConfigureAwait(false);

            using var stream = new MemoryStream(torrentBytes);
            var manager = await engine.AddAsync(
                Torrent.Load(stream),
                directory,
                new TorrentSettingsBuilder
                {
                    AllowInitialSeeding = true,
                    AllowDht = false,

                    // Обмен пирами в протоколе v2 не предусмотрен (BEP 52): адрес пира
                    // приходит из объявления раздачи (docs/PROTOCOL.md).
                    AllowPeerExchange = false,
                }.ToSettings()).ConfigureAwait(false);

            // Счётчик проверки кусков подключается до старта: иначе ранние проверки
            // прошли бы мимо счётчика.
            var watcher = new PieceWatcher(manager, PieceCount(content.Length, (int)metainfo.PieceLength));

            await manager.StartAsync().ConfigureAwait(false);
            _torrents[metainfo.Infohash] = new SwarmTorrent(manager, directory);

            var checked_ = await WaitAsync(() => watcher.Done, SeedTimeout, cancellationToken).ConfigureAwait(false);
            if (!checked_ || !watcher.AllPassed)
            {
                await StopTorrentAsync(metainfo.Infohash).ConfigureAwait(false);
                return new TorrentSeedResult(false, "Движок не принял файл для раздачи.", null);
            }

            lock (_gate)
            {
                _seeded.Add(metainfo.Infohash);
            }

            return new TorrentSeedResult(true, null, ListenAddress);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TorrentSeedResult(false, "Рой не принял файл в раздачу: " + ex.Message, null);
        }
    }

    /// <summary>
    /// Читатель: файл забирается из роя по подписанному описанию и сверяется
    /// с подписанным SHA-256 — несовпадение означает отказ (AC-03).
    /// </summary>
    public async Task<TorrentFetchResult> FetchAsync(
        TorrentMetainfo metainfo,
        string? expectedSha256,
        CancellationToken cancellationToken = default)
    {
        var file = metainfo.Files.FirstOrDefault();
        if (file is null)
        {
            return new TorrentFetchResult(false, "Описание раздачи не содержит файла.", null);
        }

        byte[] torrentBytes;
        try
        {
            torrentBytes = TorrentMetainfoBuilder.BuildTorrent(metainfo);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FormatException)
        {
            return new TorrentFetchResult(false, "Описание раздачи неверно: " + ex.Message, null);
        }

        var engine = EnsureEngine();
        if (engine is null)
        {
            return new TorrentFetchResult(false, "Рой BitTorrent недоступен.", null);
        }

        var directory = TorrentDirectory(metainfo.Infohash);
        Directory.CreateDirectory(directory);

        try
        {
            await StopTorrentAsync(metainfo.Infohash).ConfigureAwait(false);

            using var stream = new MemoryStream(torrentBytes);
            var manager = await engine.AddAsync(
                Torrent.Load(stream),
                directory,
                new TorrentSettingsBuilder
                {
                    AllowInitialSeeding = false,
                    AllowDht = false,
                    AllowPeerExchange = false,
                }.ToSettings()).ConfigureAwait(false);

            await manager.StartAsync().ConfigureAwait(false);
            _torrents[metainfo.Infohash] = new SwarmTorrent(manager, directory);

            // Адреса пиров: из объявления раздачи, полученного по сети libp2p.
            var peers = PeersOf(metainfo.Infohash);
            if (peers.Count == 0)
            {
                await StopTorrentAsync(metainfo.Infohash).ConfigureAwait(false);
                return new TorrentFetchResult(false, "Пир раздачи неизвестен: объявление не пришло.", null);
            }

            foreach (var address in peers)
            {
                if (TryPeer(address, out var peer))
                {
                    await manager.AddPeerAsync(peer).ConfigureAwait(false);
                }
            }

            var complete = await WaitAsync(() => manager.Complete, FetchTimeout, cancellationToken).ConfigureAwait(false);
            if (!complete)
            {
                await StopTorrentAsync(metainfo.Infohash).ConfigureAwait(false);
                return new TorrentFetchResult(false, "Файл не получен из роя: время ожидания истекло.", null);
            }

            var content = await ReadAsync(Path.Combine(directory, file.Name), cancellationToken).ConfigureAwait(false);

            // Проверка по подписанному SHA-256 (AC-03).
            if (!string.IsNullOrEmpty(expectedSha256))
            {
                var actual = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
                if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
                {
                    await StopTorrentAsync(metainfo.Infohash).ConfigureAwait(false);
                    return new TorrentFetchResult(false, "Файл не совпал с подписанным хешем.", null);
                }
            }

            await StopTorrentAsync(metainfo.Infohash).ConfigureAwait(false);
            return new TorrentFetchResult(true, null, content);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TorrentFetchResult(false, "Рой не отдал файл: " + ex.Message, null);
        }
    }

    /// <summary>Адрес пира запоминается для раздачи с указанным инфохэшем.</summary>
    public void AddPeer(string infohash, string address)
    {
        if (string.IsNullOrEmpty(infohash) || string.IsNullOrEmpty(address))
        {
            return;
        }

        SwarmTorrent? torrent;
        lock (_gate)
        {
            if (!_peers.TryGetValue(infohash, out var peers))
            {
                peers = [];
                _peers[infohash] = peers;
            }

            if (!peers.Contains(address))
            {
                peers.Add(address);
            }

            torrent = _torrents.GetValueOrDefault(infohash);
        }

        // Раздача уже идёт: пир подключается сразу, не дожидаясь следующей попытки.
        if (torrent is not null && TryPeer(address, out var peer))
        {
            _ = AddPeerAsync(torrent.Manager, peer);
        }
    }

    /// <summary>Известен ли пир для раздачи с указанным инфохэшем.</summary>
    public bool HasPeer(string infohash)
    {
        lock (_gate)
        {
            return _peers.TryGetValue(infohash, out var peers) && peers.Count > 0;
        }
    }

    /// <summary>Раздаётся ли сейчас файл с указанным инфохэшем.</summary>
    public bool IsSeeding(string infohash)
    {
        lock (_gate)
        {
            return _seeded.Contains(infohash);
        }
    }

    /// <summary>
    /// Раздача прекращается: торрент останавливается, рабочие файлы убираются.
    /// Так раздача заканчивается вместе с вытеснением файла из кэша (MD-05, MD-12).
    /// </summary>
    public async Task ReleaseAsync(string infohash, CancellationToken cancellationToken = default)
    {
        await StopTorrentAsync(infohash).ConfigureAwait(false);

        lock (_gate)
        {
            _peers.Remove(infohash);
        }

        var directory = TorrentDirectory(infohash);
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Каталог ещё занят движком: он удалится при следующей попытке.
        }
    }

    /// <summary>Рой останавливается целиком: освобождаются порт и рабочие файлы.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        List<SwarmTorrent> torrents;
        ClientEngine? engine;

        lock (_gate)
        {
            torrents = _torrents.Values.ToList();
            _torrents.Clear();
            _peers.Clear();
            _seeded.Clear();
            engine = _engine;
            _engine = null;
        }

        foreach (var torrent in torrents)
        {
            try
            {
                await torrent.Manager.StopAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Рой останавливается в любом случае.
            }
        }

        if (engine is not null)
        {
            await engine.StopAllAsync().ConfigureAwait(false);
            engine.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Остановка роя не должна мешать закрытию приложения.
        }

        TryDeleteDirectory(_root);
    }

    /// <summary>Движок роя: один на узел, порт выбирается свободным.</summary>
    private ClientEngine? EnsureEngine()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            if (_engine is { Disposed: false })
            {
                return _engine;
            }

            try
            {
                _port = FreePort();

                var builder = new EngineSettingsBuilder();
                builder.ListenEndPoints["IPv4"] = new IPEndPoint(IPAddress.Any, _port);

                // Обнаружение локальных пиров (LSD) в движке занимает фиксированный
                // порт 6771: два узла в одном процессе мешали бы друг другу.
                // Пиры приходят из объявления раздачи (docs/PROTOCOL.md).
                builder.AllowLocalPeerDiscovery = false;
                builder.AllowPortForwarding = false;
                builder.AutoSaveLoadDhtCache = false;
                builder.AutoSaveLoadFastResume = false;
                builder.AutoSaveLoadMagnetLinkMetadata = false;
                builder.CacheDirectory = Path.Combine(_root, "engine");

                var engine = new ClientEngine(builder.ToSettings());
                _engine = engine;
                return engine;
            }
            catch (Exception)
            {
                // Рой не поднялся: раздача невозможна, но приложение продолжает работать.
                _engine = null;
                return null;
            }
        }
    }

    /// <summary>Останавливает торрент раздачи, рабочие файлы при этом остаются.</summary>
    private async Task StopTorrentAsync(string infohash)
    {
        SwarmTorrent? torrent;
        lock (_gate)
        {
            _seeded.Remove(infohash);

            if (!_torrents.Remove(infohash, out torrent))
            {
                return;
            }
        }

        try
        {
            await torrent.Manager.StopAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Торрент уже остановлен: чинить нечего.
        }

        var engine = _engine;
        if (engine is { Disposed: false })
        {
            await engine.RemoveAsync(torrent.Manager, RemoveMode.KeepAllData).ConfigureAwait(false);
        }
    }

    /// <summary>Адреса пиров раздачи: они пришли из объявлений в сети libp2p.</summary>
    private List<string> PeersOf(string infohash)
    {
        lock (_gate)
        {
            return _peers.TryGetValue(infohash, out var peers) ? [.. peers] : [];
        }
    }

    private string TorrentDirectory(string infohash) => Path.Combine(_root, "torrents", Sanitize(infohash));

    /// <summary>Идентификатор раздачи используется как имя каталога: остаются безопасные символы.</summary>
    private static string Sanitize(string value)
    {
        var chars = value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length == 0 ? "torrent" : new string(chars);
    }

    private static int PieceCount(long size, int pieceLength)
        => size <= 0 ? 0 : (int)((size + pieceLength - 1) / pieceLength);

    /// <summary>
    /// Адрес пира превращается в <see cref="PeerInfo"/>. Движок создаёт соединение
    /// только по схемам ipv4:// и ipv6:// — адрес с обычной схемой tcp:// он принимает,
    /// но к пиру не подключается, поэтому схема выбирается по семейству адреса.
    /// </summary>
    private static bool TryPeer(string address, out PeerInfo peer)
    {
        peer = null!;

        var value = address.Trim();
        if (value.Length == 0)
        {
            return false;
        }

        // Схема из объявления отбрасывается: адрес всегда известен как IP-адрес и порт.
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            value = value[(scheme + 3)..];
        }

        var separator = value.LastIndexOf(':');
        if (separator <= 0 || separator == value.Length - 1)
        {
            return false;
        }

        var host = value[..separator].Trim('[', ']');
        var port = value[(separator + 1)..];

        if (!int.TryParse(port, out var portNumber) || portNumber is <= 0 or > 65535)
        {
            return false;
        }

        if (!IPAddress.TryParse(host, out var ip))
        {
            return false;
        }

        try
        {
            var uri = ip.AddressFamily == AddressFamily.InterNetworkV6
                ? new Uri($"ipv6://[{ip}]:{portNumber}")
                : new Uri($"ipv4://{ip}:{portNumber}");
            peer = new PeerInfo(uri);
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static async Task AddPeerAsync(TorrentManager manager, PeerInfo peer)
    {
        try
        {
            await manager.AddPeerAsync(peer).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Пир недоступен: раздача продолжится с другими пирами.
        }
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (condition())
            {
                return true;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return condition();
    }

    /// <summary>
    /// Чтение собранного файла: движок может ещё удерживать дескриптор,
    /// поэтому чтение повторяется, а общий доступ разрешён заранее (AC-14).
    /// </summary>
    private static async Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                return buffer.ToArray();
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Запись файла раздачи: сначала во временный файл, затем переименование.
    /// После убийства процесса под именем файла остаётся либо целый файл, либо ничего.
    /// </summary>
    private static void WriteAtomic(string path, byte[] data)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, data);
        File.Move(temporary, path, overwrite: true);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Каталог занят: освободится при следующем запуске.
        }
        catch (UnauthorizedAccessException)
        {
            // Каталог закрыт правами: освободится при следующем запуске.
        }
    }

    /// <summary>
    /// Адрес в локальной сети: по нему к узлу подключаются пиры извне.
    /// Если такого адреса нет, объявляется loopback.
    /// </summary>
    private static string LocalHost()
    {
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                    {
                        return address.ToString();
                    }
                }
            }
        }
        catch (Exception)
        {
            // Определение адреса не должно мешать запуску приложения.
        }

        return "127.0.0.1";
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>Торрент раздачи: менеджер движка и его рабочий каталог.</summary>
    private sealed record SwarmTorrent(TorrentManager Manager, string Directory);

    /// <summary>Счётчик проверки кусков: движок сообщает результат по каждому куску.</summary>
    private sealed class PieceWatcher
    {
        private readonly int _expected;
        private int _passed;
        private int _failed;

        public PieceWatcher(TorrentManager manager, int expected)
        {
            _expected = expected;

            manager.PieceHashed += (_, e) =>
            {
                if (e.HashPassed)
                {
                    Interlocked.Increment(ref _passed);
                }
                else
                {
                    Interlocked.Increment(ref _failed);
                }
            };
        }

        /// <summary>Проверены все куски файла.</summary>
        public bool Done => Volatile.Read(ref _passed) + Volatile.Read(ref _failed) >= _expected;

        /// <summary>Ни один кусок не разошёлся с описанием раздачи.</summary>
        public bool AllPassed => Volatile.Read(ref _failed) == 0;
    }
}
