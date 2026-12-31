using Roy.Core.Channels;
using Roy.Core.Protocol;
using Roy.Infrastructure.Sync;

namespace Roy.Core.Tests;

/// <summary>
/// Одноразовое приглашение автора (AU-03): срок 24 часа, первая активация привязывает
/// приглашение к устройству, повторное использование и передача ссылки отклоняются.
/// </summary>
public sealed class AuthorInviteTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "invite-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Приглашение_выдаётся_на_24_часа_и_одноразовое()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new TestNode(_root, "owner");

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var invite = await owner.CreateInvite.RunAsync(bootstrap.Identity.ChannelId, ct);

        Assert.True(invite.Created, invite.Error);
        Assert.NotNull(invite.Link);
        Assert.StartsWith("roy://join/", invite.Link, StringComparison.Ordinal);
        Assert.NotNull(invite.Nonce);
        Assert.InRange(
            invite.ExpiresAt - owner.Clock.UtcNow,
            ChannelInvite.AuthorInviteLifetime - TimeSpan.FromMinutes(5),
            ChannelInvite.AuthorInviteLifetime + TimeSpan.FromMinutes(5));

        // Токен разбирается и несёт одноразовый идентификатор и роль.
        Assert.True(ChannelInvite.TryParse(invite.Link!, out var parsed, out var error), error);
        Assert.Equal(ChannelInvite.KindAuthor, parsed!.Kind);
        Assert.Equal(invite.Nonce, parsed.Nonce);
        Assert.Equal(ManifestRoles.Author, parsed.Role);
        Assert.True(parsed.SingleUse);
    }

    [Fact]
    public async Task Первая_активация_привязывает_приглашение_к_устройству()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FileSyncTransport(Path.Combine(_root, "exchange"));
        using var owner = new TestNode(_root, "owner", transport);
        using var author = new TestNode(_root, "author", transport);

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var invite = await owner.CreateInvite.RunAsync(bootstrap.Identity.ChannelId, ct);
        Assert.True(invite.Created, invite.Error);

        var identity = await author.Vault.GetOrCreateAsync(ct);
        var accepted = await author.AcceptInvite.RunAsync(invite.Link!, ct);

        Assert.True(accepted.Accepted, accepted.Error);
        Assert.Equal(ChannelInvite.KindAuthor, accepted.Kind);
        Assert.Equal(identity.Fingerprint, accepted.Device);
    }

    [Fact]
    public async Task Повторное_использование_на_том_же_устройстве_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FileSyncTransport(Path.Combine(_root, "exchange"));
        using var owner = new TestNode(_root, "owner", transport);
        using var author = new TestNode(_root, "author", transport);

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var invite = await owner.CreateInvite.RunAsync(bootstrap.Identity.ChannelId, ct);

        var first = await author.AcceptInvite.RunAsync(invite.Link!, ct);
        Assert.True(first.Accepted, first.Error);

        var second = await author.AcceptInvite.RunAsync(invite.Link!, ct);
        Assert.False(second.Accepted);
        Assert.Contains("уже активировано", second.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Передача_ссылки_на_другое_устройство_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new FileSyncTransport(Path.Combine(_root, "exchange"));
        using var owner = new TestNode(_root, "owner", transport);
        using var first = new TestNode(_root, "first", transport);
        using var second = new TestNode(_root, "second", transport);

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var invite = await owner.CreateInvite.RunAsync(bootstrap.Identity.ChannelId, ct);

        var activated = await first.AcceptInvite.RunAsync(invite.Link!, ct);
        Assert.True(activated.Accepted, activated.Error);

        // Второе устройство узнаёт о привязке из записи об активации в сети.
        await first.Sync.RunAsync(ct);
        await second.Sync.RunAsync(ct);

        var transferred = await second.AcceptInvite.RunAsync(invite.Link!, ct);
        Assert.False(transferred.Accepted);
        Assert.Contains("другим устройством", transferred.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Просроченная_ссылка_отклоняется()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new TestNode(_root, "owner");
        using var author = new TestNode(_root, "author");

        var bootstrap = await owner.Bootstrap.RunAsync(ct);
        var manifest = bootstrap.Manifest;
        var signature = await owner.Store.LoadManifestSignatureAsync(manifest.Channel, ct);
        Assert.NotNull(signature);

        // Срок действия истёк: окно активации — 24 часа (AU-03).
        var expired = ChannelInvite.FromManifest(
            manifest,
            signature!,
            [],
            owner.Clock.UtcNow.AddMinutes(-1),
            singleUse: true,
            kind: ChannelInvite.KindAuthor,
            nonce: "просроченный");

        var signed = expired.Sign(owner.Signer, bootstrap.Identity.Keys.Ed25519SecretKey, bootstrap.Identity.Keys.Ed25519PublicKey);
        var result = await author.AcceptInvite.RunAsync(signed.ToUri(), ct);

        Assert.False(result.Accepted);
        Assert.Contains("истёк", result.Error, StringComparison.Ordinal);
    }
}
