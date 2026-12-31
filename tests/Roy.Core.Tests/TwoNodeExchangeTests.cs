using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Sync;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Сквозной сценарий обмена между двумя узлами (AC-02): узел A публикует пост,
/// узел B принимает инвайт, подписывается и видит канал и пост в ленте.
/// </summary>
public sealed class TwoNodeExchangeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "exchange-" + Guid.NewGuid().ToString("N"));

    private LiteDbLocalStore? _storeA;
    private LiteDbLocalStore? _storeB;

    public void Dispose()
    {
        // Хранилища держат файлы открытыми — освобождаем перед удалением каталога.
        _storeA?.Dispose();
        _storeB?.Dispose();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Узел_видит_чужой_канал_и_пост_после_обмена()
    {
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        // Общий каталог обмена — аналог общей сети пиров.
        var exchange = Path.Combine(_root, "exchange");
        var transportA = new FileSyncTransport(exchange);
        var transportB = new FileSyncTransport(exchange);

        var storeA = new LiteDbLocalStore(Path.Combine(_root, "a.db"));
        var storeB = new LiteDbLocalStore(Path.Combine(_root, "b.db"));
        _storeA = storeA;
        _storeB = storeB;

        var vaultA = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeA);
        var vaultB = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeB);

        var bootstrapA = new BootstrapIdentity(vaultA, storeA, signer, clock);
        var identityA = await bootstrapA.RunAsync(TestContext.Current.CancellationToken);

        // Узел A публикует пост и отдаёт его в сеть.
        var publishA = new PublishTextPost(storeA, vaultA, signer, clock);
        var post = await publishA.RunAsync("Новость из узла A", TestContext.Current.CancellationToken);
        await transportA.PublishAsync(post, TestContext.Current.CancellationToken);

        // Узел B принимает инвайт узла A.
        var acceptInviteB = new AcceptInvite(storeB, signer, clock);
        var manifestSignature = await storeA.LoadManifestSignatureAsync(
            identityA.Identity.ChannelId,
            TestContext.Current.CancellationToken);
        Assert.NotNull(manifestSignature);

        // Инвайт самодостаточен: несёт подписанный манифест и точку входа (§8.1).
        var invite = Core.Channels.ChannelInvite.FromManifest(
            identityA.Manifest,
            manifestSignature!,
            ["/ip4/127.0.0.1/tcp/4001"],
            DateTimeOffset.UtcNow.AddHours(24),
            singleUse: false);
        var signedInvite = invite.Sign(signer, identityA.Identity.Keys.Ed25519SecretKey, identityA.Identity.Keys.Ed25519PublicKey);

        var inviteResult = await acceptInviteB.RunAsync(signedInvite.ToUri(), TestContext.Current.CancellationToken);
        Assert.True(inviteResult.Accepted, inviteResult.Error);
        Assert.Equal(identityA.Identity.ChannelId, inviteResult.ChannelId);

        // Узел B принимает события из сети.
        var syncB = new SyncChannelEvents(storeB, transportB, signer, clock);
        var report = await syncB.RunAsync(TestContext.Current.CancellationToken);

        Assert.False(report.Unavailable);
        Assert.True(report.Accepted >= 1, $"Ожидалось принятие события, принято {report.Accepted}");

        // Пост узла A виден в ленте узла B.
        var feedB = await new ReadFeed(storeB).RunAsync(null, TestContext.Current.CancellationToken);
        var item = Assert.Single(feedB);
        Assert.Equal("Новость из узла A", item.Text);
        Assert.Equal(identityA.Manifest.Name, item.ChannelName);
    }
}
