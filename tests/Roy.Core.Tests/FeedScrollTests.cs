using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Ui.ViewModels;
using Roy.Ui.Views;

namespace Roy.Core.Tests;

/// <summary>
/// Прокрутка ленты (FE-06, AC-15): у нижнего края списка догружается
/// следующая страница, и догружается одна — на каждый шаг прокрутки.
/// </summary>
[Collection("ui")]
public sealed class FeedScrollTests : IDisposable
{
    private const int Posts = 120;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "feed-scroll-" + Guid.NewGuid().ToString("N"));

    private LiteDbLocalStore? _store;

    public void Dispose()
    {
        _store?.Dispose();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Прокрутка_вниз_подгружает_ровно_одну_страницу()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        await FillAsync(store, ct);

        var feed = new FeedViewModel(new ReadFeed(store));
        await feed.RefreshAsync();

        // Первая страница — 50 постов (FE-06).
        Assert.Equal(50, feed.Items.Count);
        Assert.True(feed.HasMoreItems);

        Window? window = null;

        var scroll = await HeadlessUi.RunAsync(() =>
        {
            var view = new FeedView { DataContext = feed };
            window = HeadlessUi.Show(view, 900, 700);

            var viewer = view.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

            if (viewer is null)
            {
                return null;
            }

            // Прокрутка к нижнему краю: смещение больше длины списка обрезается
            // по краю, и до конца остаётся меньше двух экранов.
            viewer.Offset = new Vector(0, 1_000_000);
            Dispatcher.UIThread.RunJobs();
            return viewer;
        });

        Assert.NotNull(scroll);

        try
        {
            var count = await WaitForCountAsync(feed, 100, ct);

            // Подгружена одна страница, посты не задвоились.
            Assert.Equal(100, count);
            Assert.Equal(count, feed.Items.Select(item => item.EventId).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            var opened = window;

            if (opened is not null)
            {
                await HeadlessUi.RunAsync(() =>
                {
                    opened.Close();
                    return 0;
                });
            }
        }
    }

    /// <summary>
    /// Ждёт, пока лента догрузит страницу: чтение базы идёт в фоне, а посты
    /// добавляются в список по одному — поэтому ждём и нужного размера, и
    /// устойчивого списка.
    /// </summary>
    private static async Task<int> WaitForCountAsync(FeedViewModel feed, int target, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var stableSince = DateTime.UtcNow;
        var last = feed.Items.Count;

        while (DateTime.UtcNow < deadline)
        {
            var count = feed.Items.Count;

            if (count >= target)
            {
                return count;
            }

            if (count != last)
            {
                last = count;
                stableSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - stableSince > TimeSpan.FromSeconds(2))
            {
                return count;
            }

            await Task.Delay(50, cancellationToken);
        }

        return feed.Items.Count;
    }

    /// <summary>Наполняет базу постами канала.</summary>
    private static async Task FillAsync(LiteDbLocalStore store, CancellationToken cancellationToken)
    {
        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(cancellationToken);
        var identity = bootstrap.Identity;
        var parents = new List<string>();

        for (var index = 0; index < Posts; index++)
        {
            var evt = new ChannelEvent
            {
                Type = EventTypes.PostCreate,
                Channel = identity.ChannelId,
                Author = identity.Fingerprint,
                Epoch = bootstrap.Manifest.Epoch,
                Lamport = index + 1,
                Parents = parents.Count > 0 ? [parents[^1]] : [],
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-index),
                Body = new JsonObject
                {
                    ["text"] = $"Новость номер {index} для проверки прокрутки",
                    ["allowComments"] = true,
                },
            };

            var signed = EventSigning.Sign(
                evt,
                signer,
                identity.Keys.Ed25519SecretKey,
                identity.Keys.Ed25519PublicKey);

            await store.SaveEventAsync(signed, evt.CreatedAt, cancellationToken);
            parents.Add(signed.Id);
        }
    }
}
