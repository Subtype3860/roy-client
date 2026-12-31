using Roy.Core.Protocol;
using Roy.Infrastructure.Sync;

namespace Roy.Core.Tests;

/// <summary>
/// Состав авторов канала (AU-02): владелец включает и исключает авторов, исключение
/// выпускает новую эпоху манифеста и переводит прежние записи в архив (AU-05).
/// </summary>
public sealed class AuthorTeamTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "team-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Владелец_добавляет_автора_и_автор_публикует_в_канале()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FileSyncTransport(Path.Combine(_root, "exchange"));
        using var owner = new TestNode(_root, "owner", transport);
        using var author = new TestNode(_root, "author", transport);

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var invite = await owner.CreateInvite.RunAsync(channelId, ct);
        Assert.True(invite.Created, invite.Error);

        var accepted = await author.AcceptInvite.RunAsync(invite.Link!, ct);
        Assert.True(accepted.Accepted, accepted.Error);

        var added = await owner.ManageAuthors.AddAuthorAsync(channelId, accepted.Device!, ManifestRoles.Author, ct);
        Assert.True(added.Applied, added.Error);
        Assert.Equal(2, added.Epoch);
        Assert.Equal(2, added.Authors);

        // Манифест новой эпохи уходит в сеть, автор принимает его.
        var manifest = await owner.Store.LoadManifestAsync(channelId, ct);
        var manifestEvent = ManifestDocument.Sign(
            manifest!,
            owner.Signer,
            bootstrap.Identity.Keys.Ed25519SecretKey,
            bootstrap.Identity.Keys.Ed25519PublicKey);
        await transport.PublishAsync(manifestEvent, ct);

        var authorReport = await author.Sync.RunAsync(ct);
        Assert.True(authorReport.ManifestsApplied >= 1, $"Манифест не применён: {string.Join(", ", authorReport.Rejections)}");

        // Автор публикует в канале владельца под своей подписью.
        var post = await author.Publish.RunInChannelAsync("Пост автора канала", channelId, ct);
        Assert.Equal(2, post.Epoch);
        Assert.Equal(accepted.Device, post.Author);

        await transport.PublishAsync(post, ct);
        var ownerReport = await owner.Sync.RunAsync(ct);
        Assert.True(ownerReport.Accepted >= 1, $"Пост автора не принят: {string.Join(", ", ownerReport.Rejections)}");

        var feed = await owner.Feed.RunAsync(null, ct);
        Assert.Contains(feed, item => item.Text == "Пост автора канала");
    }

    [Fact]
    public async Task Исключение_автора_останавливает_его_новые_события()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FileSyncTransport(Path.Combine(_root, "exchange"));
        using var owner = new TestNode(_root, "owner", transport);
        using var author = new TestNode(_root, "author", transport);

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var invite = await owner.CreateInvite.RunAsync(channelId, ct);
        var accepted = await author.AcceptInvite.RunAsync(invite.Link!, ct);
        Assert.True(accepted.Accepted, accepted.Error);

        await owner.ManageAuthors.AddAuthorAsync(channelId, accepted.Device!, ManifestRoles.Author, ct);

        var manifest = await owner.Store.LoadManifestAsync(channelId, ct);
        await transport.PublishAsync(
            ManifestDocument.Sign(
                manifest!,
                owner.Signer,
                bootstrap.Identity.Keys.Ed25519SecretKey,
                bootstrap.Identity.Keys.Ed25519PublicKey),
            ct);

        await author.Sync.RunAsync(ct);

        // Автор публикует до исключения.
        var post = await author.Publish.RunInChannelAsync("Пост до исключения", channelId, ct);
        await transport.PublishAsync(post, ct);
        var acceptedReport = await owner.Sync.RunAsync(ct);
        Assert.True(acceptedReport.Accepted >= 1);

        // Владелец исключает автора: новая эпоха манифеста (AU-05).
        var excluded = await owner.ManageAuthors.ExcludeAuthorAsync(channelId, accepted.Device!, ct);
        Assert.True(excluded.Applied, excluded.Error);
        Assert.Equal(3, excluded.Epoch);

        // Ранее сохранённые записи исключённого автора помечаются как архив.
        var stored = await owner.Store.LoadEventsAsync(channelId, ct);
        var archived = stored.First(e => e.Event.Author == accepted.Device);
        Assert.True(archived.Archived);

        // Архивные записи не отображаются, но сохраняются.
        var feed = await owner.Feed.RunAsync(null, ct);
        Assert.DoesNotContain(feed, item => item.Text == "Пост до исключения");
        Assert.Single(stored, e => e.Event.Author == accepted.Device);

        // Новое событие исключённого автора отклоняется.
        var newPost = await author.Publish.RunInChannelAsync("Пост после исключения", channelId, ct);
        await transport.PublishAsync(newPost, ct);
        var rejectedReport = await owner.Sync.RunAsync(ct);

        Assert.True(rejectedReport.Rejected >= 1);
        Assert.Contains(rejectedReport.Rejections, r => r.Contains("Epoch", StringComparison.Ordinal) || r.Contains("Author", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Владельца_нельзя_исключить()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new TestNode(_root, "owner");

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var result = await owner.ManageAuthors.ExcludeAuthorAsync(bootstrap.Identity.ChannelId, bootstrap.Identity.Fingerprint, ct);

        Assert.False(result.Applied);
        Assert.Contains("Владелец", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Составом_управляет_только_владелец()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FileSyncTransport(Path.Combine(_root, "exchange"));
        using var owner = new TestNode(_root, "owner", transport);
        using var author = new TestNode(_root, "author", transport);

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var invite = await owner.CreateInvite.RunAsync(channelId, ct);
        var accepted = await author.AcceptInvite.RunAsync(invite.Link!, ct);
        Assert.True(accepted.Accepted, accepted.Error);

        await owner.ManageAuthors.AddAuthorAsync(channelId, accepted.Device!, ManifestRoles.Author, ct);
        var manifest = await owner.Store.LoadManifestAsync(channelId, ct);
        await transport.PublishAsync(
            ManifestDocument.Sign(
                manifest!,
                owner.Signer,
                bootstrap.Identity.Keys.Ed25519SecretKey,
                bootstrap.Identity.Keys.Ed25519PublicKey),
            ct);
        await author.Sync.RunAsync(ct);

        // Автор не может менять состав канала (AU-02).
        var result = await author.ManageAuthors.AddAuthorAsync(channelId, "ed25519:third", ManifestRoles.Author, ct);

        Assert.False(result.Applied);
        Assert.Contains("прав", result.Error, StringComparison.Ordinal);
    }
}
