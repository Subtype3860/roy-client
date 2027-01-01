using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Messages;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;
using Roy.Infrastructure.Time;
using DeviceIdentity = Roy.Core.Identity.Identity;

namespace Roy.Core.Tests;

/// <summary>
/// Состав авторов и переписка (AU-02, DM-02): владелец включает автора вместе с ключом
/// X25519 и после этого может зашифровать ему сообщение. Без ключа переписка невозможна,
/// и об этом сказано прямо, а не после неудачной отправки.
/// </summary>
public sealed class RosterKeyTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "roster-" + Guid.NewGuid().ToString("N"));

    private readonly List<LiteDbLocalStore> _stores = [];

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Состав_хранит_ключ_X25519_автора()
    {
        var ct = TestContext.Current.CancellationToken;
        var (owner, author) = await CreatePairAsync(ct);

        var added = await owner.Roster.AddAuthorAsync(
            owner.Identity.ChannelId,
            author.Identity.Fingerprint,
            author.X25519Key,
            ManifestRoles.Author,
            ct);

        Assert.True(added.Applied, added.Error);

        var manifest = await owner.Store.LoadManifestAsync(owner.Identity.ChannelId, ct);
        Assert.NotNull(manifest);

        var entry = manifest!.Authors.First(item =>
            string.Equals(item.Ed25519PublicKey, author.Identity.Fingerprint, StringComparison.Ordinal));

        Assert.Equal(author.X25519Key, entry.X25519PublicKey);
    }

    [Fact]
    public async Task Владелец_пишет_автору_по_ключу_из_состава()
    {
        var ct = TestContext.Current.CancellationToken;
        var (owner, author) = await CreatePairAsync(ct);

        await owner.Roster.AddAuthorAsync(
            owner.Identity.ChannelId,
            author.Identity.Fingerprint,
            author.X25519Key,
            ManifestRoles.Author,
            ct);

        // Ключ берётся из состава — так же, как это делает интерфейс (DM-02).
        var manifest = await owner.Store.LoadManifestAsync(owner.Identity.ChannelId, ct);
        Assert.NotNull(manifest);

        var entry = manifest!.Authors.First(item =>
            string.Equals(item.Ed25519PublicKey, author.Identity.Fingerprint, StringComparison.Ordinal));

        var sent = await owner.Messaging.SendAsync(
            entry.Ed25519PublicKey,
            entry.X25519PublicKey,
            owner.Identity.ChannelId,
            "Привет из состава",
            ct);

        Assert.Equal(DirectMessageStatus.Sent, sent.Status);

        var envelope = owner.Network.Published.Last(item =>
            string.Equals(item.Kind, SyncMessageKinds.Direct, StringComparison.Ordinal));

        var received = await author.Messaging.ReceiveAsync(envelope, ct);

        Assert.NotNull(received);
        Assert.Equal("Привет из состава", received!.Text);
        Assert.False(received.Outgoing);
    }

    [Fact]
    public async Task Без_ключа_X25519_переписка_невозможна_и_это_сказано_прямо()
    {
        var ct = TestContext.Current.CancellationToken;
        var (owner, author) = await CreatePairAsync(ct);

        // Старый путь: в состав попадает только отпечаток Ed25519.
        await owner.Roster.AddAuthorAsync(
            owner.Identity.ChannelId,
            author.Identity.Fingerprint,
            ManifestRoles.Author,
            ct);

        var manifest = await owner.Store.LoadManifestAsync(owner.Identity.ChannelId, ct);
        Assert.NotNull(manifest);

        var entry = manifest!.Authors.First(item =>
            string.Equals(item.Ed25519PublicKey, author.Identity.Fingerprint, StringComparison.Ordinal));

        Assert.Equal(string.Empty, entry.X25519PublicKey);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            owner.Messaging.SendAsync(
                entry.Ed25519PublicKey,
                entry.X25519PublicKey,
                owner.Identity.ChannelId,
                "Привет",
                ct));

        Assert.Contains("ключ", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Смена_роли_не_стирает_ключ_X25519()
    {
        var ct = TestContext.Current.CancellationToken;
        var (owner, author) = await CreatePairAsync(ct);

        await owner.Roster.AddAuthorAsync(
            owner.Identity.ChannelId,
            author.Identity.Fingerprint,
            author.X25519Key,
            ManifestRoles.Author,
            ct);

        await owner.Roster.SetRoleAsync(
            owner.Identity.ChannelId,
            author.Identity.Fingerprint,
            ManifestRoles.Admin,
            ct);

        var manifest = await owner.Store.LoadManifestAsync(owner.Identity.ChannelId, ct);
        Assert.NotNull(manifest);

        var entry = manifest!.Authors.First(item =>
            string.Equals(item.Ed25519PublicKey, author.Identity.Fingerprint, StringComparison.Ordinal));

        Assert.Equal(ManifestRoles.Admin, entry.Role);
        Assert.Equal(author.X25519Key, entry.X25519PublicKey);
    }

    /// <summary>Два устройства с личными каналами и перепиской между ними.</summary>
    private async Task<(Node Owner, Node Author)> CreatePairAsync(CancellationToken ct)
    {
        var ownerStore = new LiteDbLocalStore(Path.Combine(_root, "owner.db"));
        var authorStore = new LiteDbLocalStore(Path.Combine(_root, "author.db"));
        _stores.Add(ownerStore);
        _stores.Add(authorStore);

        var signer = new SodiumEd25519Signer();
        var clock = new SystemClock();
        var crypto = new SodiumDirectMessageCrypto();
        var ownerVault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), ownerStore);
        var authorVault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), authorStore);

        // Первый запуск: личный канал и подписанный манифест устройства (ID-01).
        var ownerIdentity = (await new BootstrapIdentity(ownerVault, ownerStore, signer, clock).RunAsync(ct)).Identity;
        var authorIdentity = (await new BootstrapIdentity(authorVault, authorStore, signer, clock).RunAsync(ct)).Identity;

        var ownerNetwork = new DirectMessageTests.FakeTransport();
        var authorNetwork = new DirectMessageTests.FakeTransport();

        // Манифесты каналов друг друга: без них отправитель не считается доверенным (DM-08).
        await ownerStore.SaveManifestAsync(ManifestOf(authorIdentity), Array.Empty<byte>(), ct);
        await ownerStore.SubscribeAsync(authorIdentity.ChannelId, ct);
        await authorStore.SaveManifestAsync(ManifestOf(ownerIdentity), Array.Empty<byte>(), ct);
        await authorStore.SubscribeAsync(ownerIdentity.ChannelId, ct);

        var owner = new Node(
            ownerIdentity,
            ownerStore,
            ownerVault,
            signer,
            clock,
            new ManageAuthors(ownerStore, ownerVault, signer, clock, ownerNetwork),
            new DirectMessaging(ownerStore, ownerVault, signer, crypto, ownerNetwork, clock),
            ownerNetwork);

        var author = new Node(
            authorIdentity,
            authorStore,
            authorVault,
            signer,
            clock,
            new ManageAuthors(authorStore, authorVault, signer, clock, authorNetwork),
            new DirectMessaging(authorStore, authorVault, signer, crypto, authorNetwork, clock),
            authorNetwork);

        return (owner, author);
    }

    private static ChannelManifest ManifestOf(DeviceIdentity identity) => new(
        identity.ChannelId,
        ProtocolVersion.Current,
        Epoch: 1,
        Owner: new ManifestOwner(
            KeyFingerprint.Create(identity.Keys.Ed25519PublicKey),
            KeyFingerprint.Create(identity.Keys.X25519PublicKey)),
        Name: "Канал",
        Description: "Канал для личных сообщений.",
        IdenticonSeed: identity.Fingerprint,
        Authors:
        [
            new ManifestAuthor(
                KeyFingerprint.Create(identity.Keys.Ed25519PublicKey),
                KeyFingerprint.Create(identity.Keys.X25519PublicKey),
                ManifestRoles.Owner),
        ],
        Posting: ChannelManifest.DefaultPostingPolicy,
        CreatedAt: DateTimeOffset.UtcNow);

    private sealed record Node(
        DeviceIdentity Identity,
        LiteDbLocalStore Store,
        SodiumIdentityVault Vault,
        SodiumEd25519Signer Signer,
        SystemClock Clock,
        ManageAuthors Roster,
        DirectMessaging Messaging,
        DirectMessageTests.FakeTransport Network)
    {
        /// <summary>Ключ X25519 устройства в виде манифеста.</summary>
        public string X25519Key => KeyFingerprint.Create(Identity.Keys.X25519PublicKey);
    }
}
