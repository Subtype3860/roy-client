using Roy.Application.UseCases;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Комментарии (CM-01, CM-02) и фильтры ленты (CH-06, FE-01):
/// комментарий — отдельное подписанное событие со ссылкой на postId.
/// </summary>
public sealed class CommentsAndFiltersTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "comments-" + Guid.NewGuid().ToString("N"));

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
    public async Task Комментарий_относится_к_новости_и_помечается_автора_канала()
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = new BootstrapIdentity(vault, store, signer, clock);
        var identity = await bootstrap.RunAsync(TestContext.Current.CancellationToken);

        var publish = new PublishTextPost(store, vault, signer, clock);
        var post = await publish.RunAsync("Новость", TestContext.Current.CancellationToken);

        var publishComment = new PublishComment(store, vault, signer, clock);
        var comment = await publishComment.RunAsync(
            post.Id,
            "Первый комментарий",
            TestContext.Current.CancellationToken);

        // Комментарий — отдельное событие типа post.comment со ссылкой на postId.
        Assert.Equal(EventTypes.PostComment, comment.Payload["type"]?.GetValue<string>());
        Assert.Equal(post.Id, comment.Payload["postId"]?.GetValue<string>());

        var read = new ReadComments(store);
        var comments = await read.RunAsync(
            identity.Identity.ChannelId,
            post.Id,
            TestContext.Current.CancellationToken);

        var item = Assert.Single(comments);
        Assert.Equal("Первый комментарий", item.Text);
        Assert.True(item.IsChannelAuthor);
    }

    [Fact]
    public async Task Счётчик_комментариев_учитывается_в_ленте()
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(TestContext.Current.CancellationToken);

        var publish = new PublishTextPost(store, vault, signer, clock);
        var post = await publish.RunAsync("Новость", TestContext.Current.CancellationToken);

        var publishComment = new PublishComment(store, vault, signer, clock);
        await publishComment.RunAsync(post.Id, "Первый", TestContext.Current.CancellationToken);
        await publishComment.RunAsync(post.Id, "Второй", TestContext.Current.CancellationToken);

        var feed = await new ReadFeed(store).RunAsync(null, TestContext.Current.CancellationToken);
        var item = Assert.Single(feed);
        Assert.Equal(2, item.CommentCount);
    }

    [Fact]
    public async Task Фильтр_могут_выбрать_только_свой_канал()
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock)
            .RunAsync(TestContext.Current.CancellationToken);

        await new PublishTextPost(store, vault, signer, clock)
            .RunAsync("Своя новость", TestContext.Current.CancellationToken);

        // Чужой канал в подписках, но без событий.
        await store.SubscribeAsync("chan:other", TestContext.Current.CancellationToken);

        var all = await new ReadFeed(store).RunAsync(null, TestContext.Current.CancellationToken);
        Assert.Single(all);

        var filtered = await new ReadFeed(store).RunAsync(
            bootstrap.Identity.ChannelId,
            TestContext.Current.CancellationToken);
        Assert.Single(filtered);

        var empty = await new ReadFeed(store).RunAsync("chan:other", TestContext.Current.CancellationToken);
        Assert.Empty(empty);
    }

    [Fact]
    public async Task Отписка_скрывает_канал_из_ленты()
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        var bootstrap = await new BootstrapIdentity(vault, store, signer, clock)
            .RunAsync(TestContext.Current.CancellationToken);

        await new PublishTextPost(store, vault, signer, clock)
            .RunAsync("Новость", TestContext.Current.CancellationToken);

        await new UnsubscribeChannel(store).RunAsync(
            bootstrap.Identity.ChannelId,
            TestContext.Current.CancellationToken);

        var feed = await new ReadFeed(store).RunAsync(null, TestContext.Current.CancellationToken);
        Assert.Empty(feed);
    }

    [Fact]
    public async Task Пустой_комментарий_не_принимается()
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
        _store = store;

        var signer = new SodiumEd25519Signer();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);
        var clock = new SystemClock();

        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(TestContext.Current.CancellationToken);

        var publishComment = new PublishComment(store, vault, signer, clock);

        await Assert.ThrowsAsync<ArgumentException>(() => publishComment.RunAsync(
            "sha256:post",
            "   ",
            TestContext.Current.CancellationToken));
    }
}
