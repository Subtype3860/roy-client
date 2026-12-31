using Roy.Core.Channels;
using Roy.Infrastructure.Sync;

namespace Roy.Core.Tests;

/// <summary>
/// Блокировка (CH-08): заблокированный канал скрывается из ленты, его события не принимаются
/// и не ретранслируются.
/// </summary>
public sealed class BlockTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "block-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Блокировка_канала_скрывает_его_из_ленты()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FileSyncTransport(Path.Combine(_root, "exchange"));
        using var owner = new TestNode(_root, "owner", transport);
        using var reader = new TestNode(_root, "reader", transport);

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var invite = await owner.CreateInvite.RunAsync(channelId, ct);
        var accepted = await reader.AcceptInvite.RunAsync(invite.Link!, ct);
        Assert.True(accepted.Accepted, accepted.Error);

        var post = await owner.Publish.RunAsync("Новость до блокировки", ct);
        await transport.PublishAsync(post, ct);
        await reader.Sync.RunAsync(ct);

        var feedBefore = await reader.Feed.RunAsync(null, ct);
        Assert.Contains(feedBefore, item => item.Text == "Новость до блокировки");

        Assert.True(await reader.Blocks.RunAsync(BlockKinds.Channel, channelId, ct));

        var feedAfter = await reader.Feed.RunAsync(null, ct);
        Assert.DoesNotContain(feedAfter, item => item.Text == "Новость до блокировки");
    }

    [Fact]
    public async Task Блокировка_прекращает_приём_событий_канала()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FileSyncTransport(Path.Combine(_root, "exchange"));
        using var owner = new TestNode(_root, "owner", transport);
        using var reader = new TestNode(_root, "reader", transport);

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var invite = await owner.CreateInvite.RunAsync(channelId, ct);
        await reader.AcceptInvite.RunAsync(invite.Link!, ct);
        await reader.Blocks.RunAsync(BlockKinds.Channel, channelId, ct);

        var post = await owner.Publish.RunAsync("Новость после блокировки", ct);
        await transport.PublishAsync(post, ct);

        var report = await reader.Sync.RunAsync(ct);

        Assert.Equal(0, report.Accepted);
        Assert.True(report.Blocked >= 1);

        var stored = await reader.Store.LoadEventsAsync(channelId, ct);
        Assert.Empty(stored);
    }

    [Fact]
    public async Task Блокировка_автора_останавливает_его_события()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FileSyncTransport(Path.Combine(_root, "exchange"));
        using var owner = new TestNode(_root, "owner", transport);
        using var reader = new TestNode(_root, "reader", transport);

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var channelId = bootstrap.Identity.ChannelId;

        var invite = await owner.CreateInvite.RunAsync(channelId, ct);
        await reader.AcceptInvite.RunAsync(invite.Link!, ct);

        await reader.Blocks.RunAsync(BlockKinds.Author, bootstrap.Identity.Fingerprint, ct);

        var post = await owner.Publish.RunAsync("Новость заблокированного автора", ct);
        await transport.PublishAsync(post, ct);

        var report = await reader.Sync.RunAsync(ct);

        Assert.Equal(0, report.Accepted);
        Assert.True(report.Blocked >= 1);
    }

    [Fact]
    public async Task Блокировка_снимается()
    {
        var ct = TestContext.Current.CancellationToken;
        using var node = new TestNode(_root, "node");

        Assert.True(await node.Blocks.RunAsync(BlockKinds.Channel, "chan:test", ct));
        Assert.True(await node.Blocks.IsBlockedAsync("chan:test", null, ct));

        await node.Blocks.RemoveAsync(BlockKinds.Channel, "chan:test", ct);
        Assert.False(await node.Blocks.IsBlockedAsync("chan:test", null, ct));
    }
}
