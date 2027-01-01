using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Calls;
using Roy.Core.Protocol;
using Roy.Infrastructure.Crypto;
using Roy.Infrastructure.Security;
using Roy.Infrastructure.Storage;

namespace Roy.Core.Tests;

/// <summary>Подписант сигналов звонка для тестов: своя личность, хранилище и ключ устройства.</summary>
internal sealed class CallSignalFixture : IDisposable
{
    private readonly LiteDbLocalStore _store;

    public CallSignalFixture(string root, string name)
    {
        Directory.CreateDirectory(root);
        _store = new LiteDbLocalStore(Path.Combine(root, name + ".db"));

        var vault = new SodiumIdentityVault(new SodiumKeyGenerator(), new TestSecretStore(), _store);
        Authenticator = new CallSignalAuthenticator(vault, new SodiumEd25519Signer(), _store, _store);
    }

    public ICallSignalAuthenticator Authenticator { get; }

    /// <summary>Каталог собеседников: пиры из него допущены к звонку (CA-03).</summary>
    public IPeerDirectory Peers => _store;

    /// <summary>
    /// Добавляет канал с указанным составом: автор входит в манифест и в подписки.
    /// </summary>
    public async Task AddChannelAsync(string channelId, byte[] ownerKey, byte[] authorKey, CancellationToken cancellationToken = default)
    {
        var manifest = new ChannelManifest(
            channelId,
            ProtocolVersion.Current,
            Epoch: 1,
            Owner: new ManifestOwner(CallSignalEnvelope.KeyText(ownerKey), string.Empty),
            Name: "Канал",
            Description: "Канал для проверки сигналов.",
            IdenticonSeed: "seed",
            Authors: [new ManifestAuthor(CallSignalEnvelope.KeyText(authorKey), string.Empty, ManifestRoles.Author)],
            Posting: ChannelManifest.DefaultPostingPolicy,
            CreatedAt: DateTimeOffset.UtcNow);

        await _store.SaveManifestAsync(manifest, new byte[64], cancellationToken);
        await _store.SubscribeAsync(channelId, cancellationToken);
    }

    public void Dispose() => _store.Dispose();
}
