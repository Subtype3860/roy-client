using System.Security.Cryptography;
using Roy.Application.Abstractions;
using Roy.Core.Identity;
using Roy.Platform.Abstractions;

namespace Roy.Infrastructure.Security;

/// <summary>
/// Хранилище личности устройства (ID-01, ID-03, ID-05). Приватные ключи не покидают устройство:
/// они шифруются платформенным хранилищем секретов и никогда не попадают в логи.
/// </summary>
public sealed class SodiumIdentityVault : IIdentityVault
{
    private const int Ed25519SecretLength = 64;
    private const int X25519SecretLength = 32;

    private readonly IKeyGenerator _keys;
    private readonly ISecretStore _secrets;
    private readonly ILocalStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SodiumIdentityVault(IKeyGenerator keys, ISecretStore secrets, ILocalStore store)
    {
        _keys = keys;
        _secrets = secrets;
        _store = store;
    }

    public async Task<Identity?> LoadAsync(CancellationToken cancellationToken = default)
    {
        var metadata = await _store.LoadIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (metadata is null)
        {
            return null;
        }

        var secret = _secrets.Unprotect(metadata.EncryptedSecret);
        if (secret is null || secret.Length != Ed25519SecretLength + X25519SecretLength)
        {
            return null;
        }

        var edSecret = secret.AsSpan(0, Ed25519SecretLength).ToArray();
        var xSecret = secret.AsSpan(Ed25519SecretLength, X25519SecretLength).ToArray();

        return new Identity(
            new IdentityKeyPair(
                Convert.FromBase64String(metadata.Ed25519PublicKey),
                edSecret,
                Convert.FromBase64String(metadata.X25519PublicKey),
                xSecret),
            metadata.Fingerprint,
            KeyFingerprint.Short(metadata.Fingerprint),
            metadata.ChannelId);
    }

    public async Task<Identity> GetOrCreateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }

            var keys = _keys.Generate();
            var nonce = RandomNumberGenerator.GetBytes(32);
            var channelId = ChannelId.Compute(keys.Ed25519PublicKey, nonce);
            var fingerprint = KeyFingerprint.Create(keys.Ed25519PublicKey);

            var secret = new byte[Ed25519SecretLength + X25519SecretLength];
            keys.Ed25519SecretKey.CopyTo(secret, 0);
            keys.X25519SecretKey.CopyTo(secret, Ed25519SecretLength);

            var metadata = new IdentityMetadata(
                fingerprint,
                channelId,
                Convert.ToBase64String(keys.Ed25519PublicKey),
                Convert.ToBase64String(keys.X25519PublicKey),
                _secrets.Protect(secret));

            await _store.SaveIdentityAsync(metadata, cancellationToken).ConfigureAwait(false);

            return new Identity(
                keys,
                fingerprint,
                KeyFingerprint.Short(fingerprint),
                channelId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IdentityExport> ExportAsync(CancellationToken cancellationToken = default)
    {
        var identity = await GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        var metadata = await _store.LoadIdentityAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Личность не создана.");

        return new IdentityExport(identity.Fingerprint, identity.ChannelId, metadata.EncryptedSecret);
    }

    /// <summary>
    /// Импорт личности с другого устройства (ID-05). Две активные копии ключа запрещены:
    /// если такой ключ уже активен на устройстве, импорт отклоняется.
    /// </summary>
    public async Task<IdentityImportResult> ImportAsync(
        IdentityKeyPart part,
        CancellationToken cancellationToken = default)
    {
        if (part.Ed25519SecretKey.Length != Ed25519SecretLength
            || part.X25519SecretKey.Length != X25519SecretLength)
        {
            return new IdentityImportResult(false, "Ключи устройства имеют неверную длину.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = await _store.LoadIdentityAsync(cancellationToken).ConfigureAwait(false);
            if (existing is not null
                && string.Equals(existing.Fingerprint, part.Fingerprint, StringComparison.Ordinal))
            {
                return new IdentityImportResult(
                    false,
                    "На этом устройстве уже есть активная копия этого ключа — две копии запрещены (ID-05).");
            }

            var secret = new byte[Ed25519SecretLength + X25519SecretLength];
            part.Ed25519SecretKey.CopyTo(secret, 0);
            part.X25519SecretKey.CopyTo(secret, Ed25519SecretLength);

            var metadata = new IdentityMetadata(
                part.Fingerprint,
                part.ChannelId,
                Convert.ToBase64String(part.Ed25519PublicKey),
                Convert.ToBase64String(part.X25519PublicKey),
                _secrets.Protect(secret));

            await _store.SaveIdentityAsync(metadata, cancellationToken).ConfigureAwait(false);

            return new IdentityImportResult(true, null, part.Fingerprint, part.ChannelId);
        }
        finally
        {
            _gate.Release();
        }
    }
}
