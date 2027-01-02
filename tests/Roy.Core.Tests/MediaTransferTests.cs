using System.Diagnostics;
using System.Security.Cryptography;
using Roy.Application.UseCases;
using Roy.Core.Media;
using Roy.Infrastructure.Media;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;

namespace Roy.Core.Tests;

/// <summary>
/// Передача медиа между двумя узлами (§10.1, AC-22): файл идёт по торрент-рою,
/// а объявление раздачи — по сети libp2p. Передача не должна зависать.
/// </summary>
public sealed class MediaTransferTests : IDisposable
{
    /// <summary>Длина куска раздачи: 256 КБ, как в приложении.</summary>
    private const int PieceLength = 256 * 1024;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "transfer-" + Guid.NewGuid().ToString("N"));

    private readonly List<LibP2pSyncTransport> _transports = [];

    public void Dispose()
    {
        foreach (var transport in _transports)
        {
            transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Передача_идёт_сбрасывает_паузу()
    {
        var next = TransferBackoff.Next(TimeSpan.FromMilliseconds(200), progressed: true);

        Assert.Equal(TransferBackoff.MinDelay, next);
    }

    [Fact]
    public void Молчание_сети_увеличивает_паузу_вдвое()
    {
        var next = TransferBackoff.Next(TransferBackoff.MinDelay, progressed: false);

        Assert.Equal(TimeSpan.FromMilliseconds(40), next);
    }

    [Fact]
    public void Пауза_не_превышает_предел()
    {
        var delay = TransferBackoff.MinDelay;

        for (var index = 0; index < 20; index++)
        {
            delay = TransferBackoff.Next(delay, progressed: false);
        }

        Assert.Equal(TransferBackoff.MaxDelay, delay);
    }

    [Fact]
    public async Task Файл_передаётся_целиком_и_быстро()
    {
        var ct = TestContext.Current.CancellationToken;

        var mediaA = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        var mediaB = new LibP2pSyncTransport(listenHost: "127.0.0.1");
        _transports.AddRange([mediaA, mediaB]);

        await mediaA.StartAsync(ct);
        await mediaB.StartAsync(ct);

        var channel = "chan:transfer";
        mediaA.SubscribeChannel(channel);
        mediaB.SubscribeChannel(channel);
        mediaB.AddPeer(mediaA.ListenAddress);
        mediaA.AddPeer(mediaB.ListenAddress);

        var cacheA = new FileMediaCache(Path.Combine(_root, "cache-a"));
        var cacheB = new FileMediaCache(Path.Combine(_root, "cache-b"));

        // Два роя: узлы стенда не должны мешать друг другу (§4.2).
        using var swarmA = new MonoTorrentSwarm(Path.Combine(_root, "swarm-a"), "127.0.0.1");
        using var swarmB = new MonoTorrentSwarm(Path.Combine(_root, "swarm-b"), "127.0.0.1");

        var shareA = new MediaExchange(cacheA, mediaA, swarmA);
        var shareB = new MediaExchange(cacheB, mediaB, swarmB);

        // 4 МБ: шестнадцать кусков по 256 КБ.
        var content = new byte[4 * 1024 * 1024];
        RandomNumberGenerator.Fill(content);

        var metainfo = MediaShareDescription.Describe(content, "transfer-file", PieceLength);
        var offer = await shareA.ShareAsync(channel, metainfo, content, ct);

        var watch = Stopwatch.StartNew();
        var fetched = await shareB.FetchAsync(channel, metainfo, offer.Sha256, ct);
        watch.Stop();

        Assert.True(fetched.Received, fetched.Error);
        Assert.NotNull(fetched.Content);
        Assert.Equal(content.Length, fetched.Content!.Length);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(content)),
            Convert.ToHexString(SHA256.HashData(fetched.Content)));

        // Передача не должна зависать: рой забирает файл у пира без запросов по топику.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"Передача заняла {watch.Elapsed}.");
    }
}
