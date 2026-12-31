using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;

namespace Roy.Core.Tests;

/// <summary>Транспорт без сети: прикладные сценарии работают, обмена нет.</summary>
internal sealed class LoopbackTransport : ISyncTransport
{
    public bool IsAvailable => true;

    public string Description => "Тестовый транспорт без сети.";

    public Task PublishAsync(SignedEvent evt, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<SignedEvent>> ReceiveAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SignedEvent>>([]);
}

/// <summary>Тестовый узел: хранилище, личность и прикладные сценарии этапа 1.</summary>
internal sealed class TestNode : IDisposable
{
    public TestNode(string root, string name, ISyncTransport? transport = null)
    {
        Store = new LiteDbLocalStore(Path.Combine(root, name + ".db"));
        Signer = new SodiumEd25519Signer();
        Clock = new SystemClock();
        Vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), Store);
        Transport = transport ?? new LoopbackTransport();

        Bootstrap = new BootstrapIdentity(Vault, Store, Signer, Clock);
        Publish = new PublishTextPost(Store, Vault, Signer, Clock);
        PublishComment = new PublishComment(Store, Vault, Signer, Clock);
        Feed = new ReadFeed(Store);
        Sync = new SyncChannelEvents(Store, Transport, Signer, Clock);
        Blocks = new BlockChannel(Store, Clock);
        ManageAuthors = new ManageAuthors(Store, Vault, Signer, Clock);
        CreateInvite = new CreateAuthorInvite(Store, Vault, Signer, Clock);
        AcceptInvite = new AcceptInvite(Store, Signer, Clock, Vault, null, Transport);
    }

    public LiteDbLocalStore Store { get; }

    public SodiumEd25519Signer Signer { get; }

    public SystemClock Clock { get; }

    public SodiumIdentityVault Vault { get; }

    public ISyncTransport Transport { get; }

    public BootstrapIdentity Bootstrap { get; }

    public PublishTextPost Publish { get; }

    public PublishComment PublishComment { get; }

    public ReadFeed Feed { get; }

    public SyncChannelEvents Sync { get; }

    public BlockChannel Blocks { get; }

    public ManageAuthors ManageAuthors { get; }

    public CreateAuthorInvite CreateInvite { get; }

    public AcceptInvite AcceptInvite { get; }

    public void Dispose() => Store.Dispose();
}
