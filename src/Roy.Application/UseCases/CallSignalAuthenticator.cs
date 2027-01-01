using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Roy.Application.Abstractions;
using Roy.Core.Calls;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Подпись сигналов звонка ключом устройства и проверка отправителя по составу каналов (CA-03).
/// Ключ подписанта сверяется с манифестами каналов, на которые устройство подписано:
/// сигнал от постороннего отправителя не принимается. Если манифесты ещё не пришли,
/// подпись проверяется, а отправитель помечается как ещё не подтверждённый.
/// </summary>
public sealed class CallSignalAuthenticator : ICallSignalAuthenticator
{
    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;
    private readonly ILocalStore _store;
    private readonly IPeerDirectory? _peers;

    public CallSignalAuthenticator(
        IIdentityVault vault,
        IEd25519Signer signer,
        ILocalStore store,
        IPeerDirectory? peers = null)
    {
        _vault = vault;
        _signer = signer;
        _store = store;
        _peers = peers;
    }

    public async Task<JsonObject> SignAsync(string topic, JsonObject body, CancellationToken cancellationToken = default)
    {
        var identity = await _vault.GetOrCreateAsync(cancellationToken).ConfigureAwait(false);

        return CallSignalEnvelope.Wrap(
            body,
            topic,
            identity.Keys.Ed25519PublicKey,
            _signer,
            identity.Keys.Ed25519SecretKey);
    }

    public async Task<CallSignalCheck> VerifyAsync(
        string topic,
        JsonObject envelope,
        CancellationToken cancellationToken = default,
        string? senderPeerId = null)
    {
        var signerKey = CallSignalEnvelope.SignerKey(envelope);
        if (signerKey is null)
        {
            return CallSignalCheck.Reject("Сигнал звонка без ключа подписанта (CA-03).");
        }

        if (!CallSignalEnvelope.TryUnwrap(envelope, topic, signerKey, _signer, out var body, out var error) || body is null)
        {
            return CallSignalCheck.Reject(error ?? "Сигнал звонка не прошёл проверку.");
        }

        var membership = await MembershipAsync(signerKey, cancellationToken).ConfigureAwait(false);
        if (membership == Membership.Unknown)
        {
            // Пир известен по каталогу собеседников: с ним ведутся личные диалоги
            // и звонки, поэтому его сигналы принимаются (CA-03).
            if (!await IsKnownPeerAsync(senderPeerId, cancellationToken).ConfigureAwait(false))
            {
                return CallSignalCheck.Reject("Отправитель сигнала не входит в состав известных каналов (CA-03).");
            }
        }

        return CallSignalCheck.Accept(CallSignalEnvelope.KeyText(signerKey), body);
    }

    /// <summary>
    /// Известен ли отправитель по каталогу собеседников: такие пиры доступны
    /// для звонка и личных диалогов (CA-03).
    /// </summary>
    private async Task<bool> IsKnownPeerAsync(string? senderPeerId, CancellationToken cancellationToken)
    {
        if (_peers is null || string.IsNullOrWhiteSpace(senderPeerId))
        {
            return false;
        }

        foreach (var peer in await _peers.ListPeersAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(peer.PeerId, senderPeerId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private enum Membership
    {
        /// <summary>Отправитель входит в состав известного канала.</summary>
        Known,

        /// <summary>Отправитель не входит в состав известных каналов.</summary>
        Unknown,

        /// <summary>Манифесты ещё не получены: подпись проверена, отправитель ещё не подтверждён.</summary>
        UnknownYet
    }

    private async Task<Membership> MembershipAsync(byte[] signerKey, CancellationToken cancellationToken)
    {
        var channels = await _store.LoadSubscribedChannelsAsync(cancellationToken).ConfigureAwait(false);
        var manifests = 0;

        foreach (var channelId in channels)
        {
            var manifest = await _store.LoadManifestAsync(channelId, cancellationToken).ConfigureAwait(false);
            if (manifest is null)
            {
                continue;
            }

            manifests++;

            if (IsMember(manifest, signerKey))
            {
                return Membership.Known;
            }
        }

        return manifests == 0 ? Membership.UnknownYet : Membership.Unknown;
    }

    private static bool IsMember(ChannelManifest manifest, byte[] signerKey)
    {
        if (SameKey(manifest.Owner.Ed25519PublicKey, signerKey))
        {
            return true;
        }

        foreach (var author in manifest.Authors)
        {
            if (SameKey(author.Ed25519PublicKey, signerKey))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SameKey(string keyText, byte[] expected)
    {
        if (string.IsNullOrWhiteSpace(keyText))
        {
            return false;
        }

        try
        {
            var body = keyText.StartsWith("ed25519:", StringComparison.Ordinal) ? keyText["ed25519:".Length..] : keyText;
            var decoded = Hashing.Base32Decode(body);
            return decoded.Length == expected.Length && CryptographicOperations.FixedTimeEquals(decoded, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
