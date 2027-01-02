using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.Feed;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using Roy.Ui.ViewModels;

namespace Roy.Core.Tests;

/// <summary>
/// Постраничная загрузка ленты (FE-06): большие списки грузятся порциями,
/// счётчики комментариев считаются для постов страницы, а страницы не
/// пересекаются.
/// </summary>
public sealed class FeedPagingTests : IDisposable
{
    private const int Posts = 120;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "paging-" + Guid.NewGuid().ToString("N"));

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
    public async Task Страницы_ленты_не_пересекаются_и_дают_всю_ленту()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);
        await FillAsync(store, signer, bootstrap.Identity, bootstrap.Manifest, clock, ct);

        var feed = new ReadFeed(store);

        var first = await feed.RunPageAsync(null, null, 50, ct);
        var second = await feed.RunPageAsync(null, first.Cursor, 50, ct);
        var third = await feed.RunPageAsync(null, second.Cursor, 50, ct);

        Assert.Equal(50, first.Items.Count);
        Assert.Equal(50, second.Items.Count);
        Assert.Equal(20, third.Items.Count);

        var ids = first.Items.Concat(second.Items).Concat(third.Items).Select(item => item.EventId).ToList();
        Assert.Equal(Posts, ids.Count);
        Assert.Equal(Posts, ids.Distinct(StringComparer.Ordinal).Count());

        // Порядок ленты — от новых к старым.
        var times = first.Items.Concat(second.Items).Concat(third.Items).Select(item => item.EffectiveCreatedAt).ToList();
        Assert.True(
            times.Zip(times.Skip(1), (left, right) => left >= right).All(ordered => ordered),
            "Порядок ленты нарушен.");
    }

    [Fact]
    public async Task Счётчик_комментариев_считается_для_постов_страницы()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LiteDbLocalStore(Path.Combine(_root, "comments.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);
        await FillAsync(store, signer, bootstrap.Identity, bootstrap.Manifest, clock, ct);

        var page = await new ReadFeed(store).RunPageAsync(null, null, 10, ct);

        Assert.Equal(10, page.Items.Count);
        Assert.All(page.Items, item => Assert.True(item.CommentCount > 0, $"У поста {item.EventId} нет комментариев."));
    }

    [Fact]
    public async Task Лента_в_интерфейсе_грузится_постранично()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LiteDbLocalStore(Path.Combine(_root, "viewmodel.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);
        await FillAsync(store, signer, bootstrap.Identity, bootstrap.Manifest, clock, ct);

        var feed = new FeedViewModel(new ReadFeed(store));
        await feed.RefreshAsync();

        // Первая страница — 50 постов, список ещё можно продолжать (FE-06).
        Assert.Equal(50, feed.Items.Count);
        Assert.True(feed.HasMoreItems);

        await feed.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(100, feed.Items.Count);
        Assert.True(feed.HasMoreItems);

        await feed.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(Posts, feed.Items.Count);
        Assert.False(feed.HasMoreItems);
    }

    /// <summary>
    /// Посты с одинаковым временем не теряются и не повторяются: курсор
    /// страницы опирается на пару «время + идентификатор» (FE-06).
    /// </summary>
    [Fact]
    public async Task Посты_с_одинаковым_временем_не_теряются_и_не_повторяются()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LiteDbLocalStore(Path.Combine(_root, "ties.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock).RunAsync(ct);
        await FillAsync(store, signer, bootstrap.Identity, bootstrap.Manifest, clock, ct, sameTime: true);

        var feed = new ReadFeed(store);
        FeedCursor? cursor = null;
        var ids = new List<string>();

        for (var page = 0; page < 20; page++)
        {
            var result = await feed.RunPageAsync(null, cursor, 10, ct);
            if (result.Items.Count == 0)
            {
                break;
            }

            ids.AddRange(result.Items.Select(item => item.EventId));
            cursor = result.Cursor;

            if (result.Items.Count < 10)
            {
                break;
            }
        }

        Assert.Equal(Posts, ids.Count);
        Assert.Equal(Posts, ids.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>Наполнение канала: посты и комментарии к ним.</summary>
    private static async Task FillAsync(
        LiteDbLocalStore store,
        SodiumEd25519Signer signer,
        Roy.Core.Identity.Identity identity,
        ChannelManifest manifest,
        IClock clock,
        CancellationToken cancellationToken,
        bool sameTime = false)
    {
        var postIds = new List<string>();

        for (var index = 0; index < Posts; index++)
        {
            var evt = new ChannelEvent
            {
                Type = EventTypes.PostCreate,
                Channel = identity.ChannelId,
                Author = identity.Fingerprint,
                Epoch = manifest.Epoch,
                Lamport = index + 1,
                Parents = [],
                CreatedAt = sameTime ? clock.UtcNow : clock.UtcNow.AddSeconds(-index),
                Body = new JsonObject
                {
                    ["text"] = $"Новость {index}",
                    ["allowComments"] = true,
                },
            };

            var signed = EventSigning.Sign(
                evt,
                signer,
                identity.Keys.Ed25519SecretKey,
                identity.Keys.Ed25519PublicKey);

            await store.SaveEventAsync(signed, evt.CreatedAt, cancellationToken);
            postIds.Add(signed.Id);
        }

        for (var index = 0; index < postIds.Count; index++)
        {
            var evt = new ChannelEvent
            {
                Type = EventTypes.PostComment,
                Channel = identity.ChannelId,
                Author = identity.Fingerprint,
                Epoch = manifest.Epoch,
                Lamport = Posts + index + 1,
                Parents = [],
                CreatedAt = sameTime ? clock.UtcNow : clock.UtcNow.AddSeconds(-index),
                Body = new JsonObject
                {
                    ["postId"] = postIds[index],
                    ["text"] = $"Комментарий {index}",
                },
            };

            var signed = EventSigning.Sign(
                evt,
                signer,
                identity.Keys.Ed25519SecretKey,
                identity.Keys.Ed25519PublicKey);

            await store.SaveEventAsync(signed, evt.CreatedAt, cancellationToken);
        }
    }
}
