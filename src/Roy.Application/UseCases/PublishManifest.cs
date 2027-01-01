using System.Text;
using Roy.Application.Abstractions;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Публикация собственного манифеста в сети (AU-08, §8.2 шаг 0): манифест публикуется в топике
/// канала и периодически ретранслируется, чтобы новый подписчик получил канал по инвайту.
/// </summary>
public sealed class PublishManifest
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly IClock _clock;
    private readonly INetworkSyncTransport? _network;

    public PublishManifest(
        ILocalStore store,
        IIdentityVault vault,
        IEd25519Signer signer,
        IClock clock,
        INetworkSyncTransport? network = null)
    {
        _store = store;
        _vault = vault;
        _signer = signer;
        _clock = clock;
        _network = network;
    }

    /// <summary>Подписывает и публикует манифест канала. Возвращает false, если канал не наш.</summary>
    public async Task<bool> RunAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var manifest = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            return false;
        }

        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        if (!manifest.IsOwnerKey(identity.Fingerprint))
        {
            return false;
        }

        var evt = ManifestDocument.Sign(manifest, _signer, identity.Keys.Ed25519SecretKey, identity.Keys.Ed25519PublicKey);
        await _store.SaveManifestAsync(manifest, evt.Signature, cancellationToken).ConfigureAwait(false);

        if (_network is not null)
        {
            var payload = evt.ToJson();

            await _network.PublishMessageAsync(
                new SyncMessage(SyncMessageKinds.Event, channelId, payload),
                cancellationToken).ConfigureAwait(false);

            // Манифест уходит в DHT, а устройство становится его провайдером (§8.2, шаг 0):
            // новый подписчик получает канал по инвайту без прямого контакта с автором.
            await _network.PublishManifestAsync(
                channelId,
                Encoding.UTF8.GetBytes(payload.ToJsonString()),
                cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Периодическая ретрансляция манифестов каналов, которыми устройство владеет (AU-08).
    /// </summary>
    public async Task<int> RetransmitAsync(CancellationToken cancellationToken = default)
    {
        var published = 0;
        foreach (var channelId in await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await RunAsync(channelId, cancellationToken).ConfigureAwait(false))
            {
                published++;
            }
        }

        return published;
    }
}
