using Roy.Application.UseCases;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>
/// Приглашение в канал между двумя устройствами (CH-04, §8.1): так второй экземпляр
/// приложения входит в канал вызывающего и встречает его в общем топике сигналинга звонка.
/// </summary>
public sealed class CallInviteTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "callinvite-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Приглашение_в_канал_принимается_другим_устройством()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        using var storeA = new LiteDbLocalStore(Path.Combine(_root, "a.db"));
        using var storeB = new LiteDbLocalStore(Path.Combine(_root, "b.db"));
        var vaultA = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeA);
        var vaultB = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeB);

        // Устройство A: личность, личный канал и подписанный манифест (ID-01).
        var identityA = (await new BootstrapIdentity(vaultA, storeA, signer, clock).RunAsync(ct)).Identity;

        var invite = await new CreateChannelInvite(storeA, vaultA, signer, clock)
            .RunAsync(
                identityA.ChannelId,
                ["/ip4/127.0.0.1/tcp/4001/p2p/12D3KooWTest"],
                cancellationToken: ct);

        Assert.NotNull(invite);

        // Устройство B принимает приглашение и попадает в канал вызывающего (§8.1).
        var accepted = await new AcceptInvite(storeB, signer, clock, vaultB).RunAsync(invite!.ToUri(), ct);

        Assert.True(accepted.Accepted, accepted.Error);
        Assert.Equal(identityA.ChannelId, accepted.ChannelId);
        Assert.Contains(identityA.ChannelId, await storeB.LoadSubscribedChannelsAsync(ct));
        Assert.NotNull(await storeB.LoadManifestAsync(identityA.ChannelId, ct));
    }

    [Fact]
    public async Task Чужое_устройство_не_создаёт_приглашение_в_чужой_канал()
    {
        var ct = TestContext.Current.CancellationToken;
        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();

        using var storeA = new LiteDbLocalStore(Path.Combine(_root, "a.db"));
        using var storeB = new LiteDbLocalStore(Path.Combine(_root, "b.db"));
        var vaultA = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeA);
        var vaultB = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), storeB);

        var identityA = (await new BootstrapIdentity(vaultA, storeA, signer, clock).RunAsync(ct)).Identity;
        await new BootstrapIdentity(vaultB, storeB, signer, clock).RunAsync(ct);

        // Подписать приглашение в чужой канал может только владелец (§8.1).
        var invite = await new CreateChannelInvite(storeB, vaultB, signer, clock)
            .RunAsync(
                identityA.ChannelId,
                ["/ip4/127.0.0.1/tcp/4001/p2p/12D3KooWTest"],
                cancellationToken: ct);

        Assert.Null(invite);
    }
}
