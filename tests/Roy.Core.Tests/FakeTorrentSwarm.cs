using Roy.Application.Abstractions;
using Roy.Core.Media;

namespace Roy.Core.Tests;

/// <summary>
/// Рой без сети: содержимое раздачи хранится в памяти и отдаётся по запросу.
/// Нужен там, где проверяется логика обмена и кэша, а не сам протокол
/// BitTorrent: настоящий рой проверяется сквозными тестами (AC-03, AC-14).
/// </summary>
public sealed class FakeTorrentSwarm : ITorrentSwarm
{
    private readonly Dictionary<string, byte[]> _seeded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _peers = new(StringComparer.Ordinal);

    /// <summary>Что рой отдаст вместо раздачи: подмена файла для проверки отказа.</summary>
    public byte[]? Substitute { get; set; }

    /// <summary>Сколько раз рой отдавал файл: по этому видно повторную попытку.</summary>
    public int Fetches { get; private set; }

    /// <summary>Сколько раз файл вставал в раздачу.</summary>
    public int Seeds { get; private set; }

    public bool IsAvailable { get; set; } = true;

    public string ListenAddress => "127.0.0.1:6881";

    public Task<TorrentSeedResult> SeedAsync(
        TorrentMetainfo metainfo,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        Seeds++;
        _seeded[metainfo.Infohash] = content;
        return Task.FromResult(new TorrentSeedResult(true, null, ListenAddress));
    }

    public Task<TorrentFetchResult> FetchAsync(
        TorrentMetainfo metainfo,
        string? expectedSha256,
        CancellationToken cancellationToken = default)
    {
        Fetches++;

        if (!_seeded.TryGetValue(metainfo.Infohash, out var content))
        {
            return Task.FromResult(new TorrentFetchResult(false, "Раздачи нет в рое.", null));
        }

        return Task.FromResult(new TorrentFetchResult(true, null, Substitute ?? content));
    }

    public void AddPeer(string infohash, string address)
    {
        if (!_peers.TryGetValue(infohash, out var peers))
        {
            peers = [];
            _peers[infohash] = peers;
        }

        peers.Add(address);
    }

    public bool HasPeer(string infohash)
        => _peers.TryGetValue(infohash, out var peers) && peers.Count > 0;

    public bool IsSeeding(string infohash) => _seeded.ContainsKey(infohash);

    public Task ReleaseAsync(string infohash, CancellationToken cancellationToken = default)
    {
        _seeded.Remove(infohash);
        _peers.Remove(infohash);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
