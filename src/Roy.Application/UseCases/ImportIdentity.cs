using System.Text;
using Roy.Application.Abstractions;
using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Application.UseCases;

/// <summary>
/// Импорт личности с другого устройства (ID-05): принимаются две части — ключ и подпись владельца.
/// Перед импортом показывается предупреждение о необратимости, импорт требует явного
/// подтверждения, что прежнее устройство выведено из использования.
/// </summary>
public sealed class ImportIdentity
{
    /// <summary>Предупреждение при импорте (ID-05).</summary>
    public const string Warning =
        "Импорт необратим: прежнее устройство больше не сможет подписывать события от вашего имени. "
        + "Старую копию ключа нельзя отозвать без новой ротации. "
        + "Две активные копии ключа запрещены — убедитесь, что прежнее устройство выведено из использования.";

    private readonly IIdentityVault _vault;
    private readonly IEd25519Signer _signer;

    public ImportIdentity(IIdentityVault vault, IEd25519Signer signer)
    {
        _vault = vault;
        _signer = signer;
    }

    /// <summary>Разбор и проверка частей переноса без изменения состояния устройства.</summary>
    public Task<ImportPreview> PreviewAsync(
        string keyPart,
        string signaturePart,
        string? passphrase = null,
        CancellationToken cancellationToken = default)
    {
        if (!IdentityTransfer.TryParseKeyUri(keyPart, passphrase, out var part, out var error) || part is null)
        {
            return Task.FromResult(new ImportPreview(false, error ?? "Некорректная часть 1 переноса."));
        }

        if (!IdentityTransfer.TryParseSignatureUri(signaturePart, out var signature, out var fingerprint, out error)
            || signature is null)
        {
            return Task.FromResult(new ImportPreview(false, error ?? "Некорректная часть 2 переноса."));
        }

        if (!IdentityTransfer.TryGetKeyToken(keyPart, out var token, out error) || token is null)
        {
            return Task.FromResult(new ImportPreview(false, error ?? "Некорректная часть 1 переноса."));
        }

        // Подпись владельца проверяется публичным ключом из части 1 (§5.3).
        if (!_signer.Verify(signature, IdentityTransfer.SigningInput(token), part.Ed25519PublicKey))
        {
            return Task.FromResult(new ImportPreview(false, "Подпись владельца неверна."));
        }

        // Отпечаток обязан соответствовать публичному ключу из переноса.
        if (!string.Equals(part.Fingerprint, KeyFingerprint.Create(part.Ed25519PublicKey), StringComparison.Ordinal))
        {
            return Task.FromResult(new ImportPreview(false, "Отпечаток ключа не соответствует перенесённому ключу."));
        }

        if (!string.Equals(fingerprint, part.Fingerprint, StringComparison.Ordinal))
        {
            return Task.FromResult(new ImportPreview(false, "Части переноса относятся к разным ключам."));
        }

        return Task.FromResult(new ImportPreview(true, null, part.Fingerprint, part.ChannelId, Warning));
    }

    /// <summary>
    /// Импорт личности. Требуется явное подтверждение: прежнее устройство выведено из использования.
    /// </summary>
    public async Task<IdentityImportResult> RunAsync(
        string keyPart,
        string signaturePart,
        string? passphrase = null,
        bool confirmed = false,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewAsync(keyPart, signaturePart, passphrase, cancellationToken).ConfigureAwait(false);
        if (!preview.Accepted)
        {
            return new IdentityImportResult(false, preview.Error);
        }

        if (!confirmed)
        {
            return new IdentityImportResult(false, "Импорт требует явного подтверждения.");
        }

        if (!IdentityTransfer.TryParseKeyUri(keyPart, passphrase, out var part, out _) || part is null)
        {
            return new IdentityImportResult(false, "Некорректная часть 1 переноса.");
        }

        return await _vault.ImportAsync(part, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Разобранные части переноса: отпечаток, канал и предупреждение (ID-05).</summary>
public sealed record ImportPreview(
    bool Accepted,
    string? Error,
    string? Fingerprint = null,
    string? ChannelId = null,
    string? Warning = null);
