using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Комментарии к новости (CM-03): автор может закрыть комментарии. Признак
/// подписан вместе с текстом новости, поэтому запрет проверяется получателем:
/// комментарий к закрытой новости не публикуется, не принимается из сети
/// и не остаётся в ленте.
/// </summary>
public sealed class CommentPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "comments-" + Guid.NewGuid().ToString("N"));

    private readonly List<LiteDbLocalStore> _stores = [];

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Файл базы может быть ещё открыт: временный каталог теста не мешает.
            }
        }
    }

    [Fact]
    public async Task Новость_публикуется_с_закрытыми_комментариями()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, vault, signer, clock) = await CreateOwnerAsync(ct);

        var post = await new PublishTextPost(store, vault, signer, clock).RunAsync("Новость без комментариев", false, ct);

        Assert.False(post.Payload["allowComments"]?.GetValue<bool>() ?? true);

        var feed = await new ReadFeed(store).RunAsync(null, ct);
        var item = Assert.Single(feed);
        Assert.False(item.AllowComments);
    }

    [Fact]
    public async Task Комментарий_к_закрытой_новости_не_публикуется()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, vault, signer, clock) = await CreateOwnerAsync(ct);

        var post = await new PublishTextPost(store, vault, signer, clock).RunAsync("Новость без комментариев", false, ct);

        var publishComment = new PublishComment(store, vault, signer, clock);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            publishComment.RunAsync(post.Id, "Комментарий", ct));
        Assert.Contains("CM-03", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Комментарий_к_открытой_новости_принимается()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, vault, signer, clock) = await CreateOwnerAsync(ct);

        var post = await new PublishTextPost(store, vault, signer, clock).RunAsync("Обычная новость", ct);
        Assert.True(post.Payload["allowComments"]?.GetValue<bool>() ?? false);

        var comment = await new PublishComment(store, vault, signer, clock).RunAsync(post.Id, "Комментарий", ct);
        Assert.Equal(post.Id, comment.Payload["postId"]?.GetValue<string>());

        var feed = await new ReadFeed(store).RunAsync(null, ct);
        var item = Assert.Single(feed);
        Assert.True(item.AllowComments);
        Assert.Equal(1, item.CommentCount);
    }

    [Fact]
    public async Task Чужой_комментарий_к_закрытой_новости_не_принимается()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, vault, signer, clock) = await CreateOwnerAsync(ct);

        var owner = await vault.GetOrCreateAsync(ct);
        var post = await new PublishTextPost(store, vault, signer, clock).RunAsync("Новость без комментариев", false, ct);

        // Автор из состава авторов канала, но не владелец.
        var strangerStore = NewStore("stranger.db");
        var stranger = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), strangerStore);
        var strangerIdentity = await stranger.GetOrCreateAsync(ct);

        var added = await new ManageAuthors(store, vault, signer, clock).AddAuthorAsync(
            owner.ChannelId,
            KeyFingerprint.Create(strangerIdentity.Keys.Ed25519PublicKey),
            ManifestRoles.Author,
            ct);
        Assert.True(added.Applied, added.Error);

        var comment = await BuildCommentAsync(
            owner.ChannelId,
            post.Id,
            "Комментарий постороннего",
            strangerIdentity.Fingerprint,
            strangerIdentity.Keys.Ed25519SecretKey,
            strangerIdentity.Keys.Ed25519PublicKey,
            added.Epoch,
            lamport: 2,
            signer,
            clock);

        var sync = new SyncChannelEvents(store, new EventListTransport(comment), signer, clock);
        var report = await sync.RunAsync(ct);

        Assert.Contains("comment-disabled", report.Rejections);
        Assert.Equal(0, report.Accepted);

        var comments = await new ReadComments(store).RunAsync(owner.ChannelId, post.Id, ct);
        Assert.Empty(comments);
    }

    [Fact]
    public async Task Комментарий_пришедший_раньше_новости_снимается_с_публикации()
    {
        var ct = TestContext.Current.CancellationToken;
        var (store, vault, signer, clock) = await CreateOwnerAsync(ct);

        var owner = await vault.GetOrCreateAsync(ct);

        // Новость с закрытыми комментариями ещё не пришла: комментарий приходит первым.
        var post = await BuildPostAsync(
            owner.ChannelId,
            "Новость без комментариев",
            allowComments: false,
            owner.Keys.Ed25519SecretKey,
            owner.Keys.Ed25519PublicKey,
            owner.Fingerprint,
            signer,
            clock);

        var comment = await BuildCommentAsync(
            owner.ChannelId,
            post.Id,
            "Опоздавший комментарий",
            owner.Fingerprint,
            owner.Keys.Ed25519SecretKey,
            owner.Keys.Ed25519PublicKey,
            epoch: 1,
            lamport: 2,
            signer,
            clock);

        var sync = new SyncChannelEvents(store, new EventListTransport(comment, post), signer, clock);
        var report = await sync.RunAsync(ct);

        Assert.Equal(2, report.Accepted);
        Assert.DoesNotContain("comment-disabled", report.Rejections);

        // Новость пришла и сняла комментарий с публикации (CM-03).
        var comments = await new ReadComments(store).RunAsync(owner.ChannelId, post.Id, ct);
        Assert.Empty(comments);

        var feed = await new ReadFeed(store).RunAsync(null, ct);
        var item = Assert.Single(feed);
        Assert.False(item.AllowComments);
        Assert.Equal(0, item.CommentCount);
    }

    /// <summary>Устройство владельца: личность, личный канал и манифест.</summary>
    private async Task<(LiteDbLocalStore Store, SodiumIdentityVault Vault, SodiumEd25519Signer Signer, SystemClock Clock)>
        CreateOwnerAsync(CancellationToken cancellationToken)
    {
        var store = NewStore("owner.db");
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();
        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), store);

        await new BootstrapIdentity(vault, store, signer, clock).RunAsync(cancellationToken);

        return (store, vault, signer, clock);
    }

    /// <summary>Хранилище устройства: отдельный файл базы на каждое устройство.</summary>
    private LiteDbLocalStore NewStore(string name)
    {
        var store = new LiteDbLocalStore(Path.Combine(_root, name));
        _stores.Add(store);
        return store;
    }

    /// <summary>Подписанная новость с заданным признаком комментариев.</summary>
    private static Task<SignedEvent> BuildPostAsync(
        string channelId,
        string text,
        bool allowComments,
        byte[] secretKey,
        byte[] publicKey,
        string author,
        SodiumEd25519Signer signer,
        SystemClock clock,
        long lamport = 1)
    {
        var evt = new ChannelEvent
        {
            Type = EventTypes.PostCreate,
            Channel = channelId,
            Author = author,
            Epoch = 1,
            Lamport = lamport,
            Parents = [],
            CreatedAt = clock.UtcNow,
            Body = new JsonObject
            {
                ["text"] = text,
                ["allowComments"] = allowComments,
            },
        };

        return Task.FromResult(EventSigning.Sign(evt, signer, secretKey, publicKey));
    }

    /// <summary>Подписанный комментарий от указанного автора.</summary>
    private static Task<SignedEvent> BuildCommentAsync(
        string channelId,
        string postId,
        string text,
        string author,
        byte[] secretKey,
        byte[] publicKey,
        int epoch,
        long lamport,
        SodiumEd25519Signer signer,
        SystemClock clock)
    {
        var evt = new ChannelEvent
        {
            Type = EventTypes.PostComment,
            Channel = channelId,
            Author = author,
            Epoch = epoch,
            Lamport = lamport,
            Parents = [],
            CreatedAt = clock.UtcNow,
            Body = new JsonObject
            {
                ["postId"] = postId,
                ["text"] = text,
            },
        };

        return Task.FromResult(EventSigning.Sign(evt, signer, secretKey, publicKey));
    }

    /// <summary>Транспорт, отдающий перечисленные события по одному разу.</summary>
    private sealed class EventListTransport : ISyncTransport
    {
        private readonly IReadOnlyList<SignedEvent> _events;
        private bool _sent;

        public EventListTransport(params SignedEvent[] events) => _events = events;

        public bool IsAvailable => true;

        public string Description => "Транспорт перечня событий";

        public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            if (_sent)
            {
                return Task.FromResult<IReadOnlyList<SignedEvent>>([]);
            }

            _sent = true;
            return Task.FromResult(_events);
        }
    }
}
