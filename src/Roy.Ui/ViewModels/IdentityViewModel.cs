using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Экран «Личность»: полный ключ в QR (ID-02), резервная копия в двух частях и импорт
/// с другого устройства (ID-05).
/// </summary>
public sealed partial class IdentityViewModel : ViewModelBase
{
    private readonly ExportIdentity _export;
    private readonly ImportIdentity _import;
    private readonly IIdentityVault _vault;
    private readonly Action? _onClose;

    [ObservableProperty]
    private string _shortFingerprint = string.Empty;

    [ObservableProperty]
    private string _fingerprint = string.Empty;

    [ObservableProperty]
    private string _channelId = string.Empty;

    /// <summary>Строка QR с полным публичным ключом (ID-02).</summary>
    [ObservableProperty]
    private string _publicKeyQr = string.Empty;

    /// <summary>Полный публичный ключ текстом.</summary>
    [ObservableProperty]
    private string _publicKeyText = string.Empty;

    /// <summary>Часть 1 переноса: ключ (ID-05).</summary>
    [ObservableProperty]
    private string? _exportKeyPart;

    /// <summary>Часть 2 переноса: подпись владельца (ID-05).</summary>
    [ObservableProperty]
    private string? _exportSignaturePart;

    /// <summary>Кодовая фраза для защиты секрета при экспорте.</summary>
    [ObservableProperty]
    private string _passphrase = string.Empty;

    [ObservableProperty]
    private string _importKeyPart = string.Empty;

    [ObservableProperty]
    private string _importSignaturePart = string.Empty;

    /// <summary>Предупреждение при импорте (ID-05).</summary>
    [ObservableProperty]
    private string? _importWarning;

    /// <summary>Части разобраны и подпись проверена — можно импортировать.</summary>
    [ObservableProperty]
    private bool _importReady;

    /// <summary>Прежнее устройство выведено из использования — явное подтверждение.</summary>
    [ObservableProperty]
    private bool _previousDeviceDecommissioned;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    public IdentityViewModel(
        ExportIdentity export,
        ImportIdentity import,
        IIdentityVault vault,
        Action? onClose = null)
    {
        _export = export;
        _import = import;
        _vault = vault;
        _onClose = onClose;
    }

    [RelayCommand]
    private void Close() => _onClose?.Invoke();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var identity = await _vault.GetOrCreateAsync().ConfigureAwait(true);

        ShortFingerprint = identity.ShortFingerprint;
        Fingerprint = identity.Fingerprint;
        ChannelId = identity.ChannelId;

        // QR с полным публичным ключом: отпечаток Ed25519 и ключ X25519 (ID-02).
        var payload = new JsonObject
        {
            ["v"] = ProtocolVersion.Current,
            ["kind"] = "roy.identity.public",
            ["fingerprint"] = identity.Fingerprint,
            ["x25519"] = Convert.ToBase64String(identity.Keys.X25519PublicKey),
        };

        PublicKeyQr = CanonicalJson.SerializeToString(payload);
        PublicKeyText = payload.ToJsonString();
    }

    /// <summary>Создание двух частей переноса (ID-05).</summary>
    [RelayCommand]
    private async Task ExportAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;

        try
        {
            var parts = await _export.RunAsync(Passphrase).ConfigureAwait(true);
            ExportKeyPart = parts.KeyPart;
            ExportSignaturePart = parts.SignaturePart;
            StatusMessage = "Две части переноса готовы: часть 1 — ключ, часть 2 — подпись владельца.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>Проверка частей переноса перед импортом.</summary>
    [RelayCommand]
    private async Task PreviewImportAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;
        ImportWarning = null;
        ImportReady = false;

        var preview = await _import
            .PreviewAsync(ImportKeyPart, ImportSignaturePart, Passphrase)
            .ConfigureAwait(true);

        if (!preview.Accepted)
        {
            ErrorMessage = preview.Error;
            return;
        }

        ImportWarning = preview.Warning;
        ImportReady = true;
        StatusMessage = $"Ключ {preview.Fingerprint}, канал {preview.ChannelId}. Проверьте подтверждение и импортируйте.";
    }

    /// <summary>Импорт личности — только с явным подтверждением (ID-05).</summary>
    [RelayCommand]
    private async Task ImportAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;

        if (!PreviousDeviceDecommissioned)
        {
            ErrorMessage = "Импорт требует подтверждения, что прежнее устройство выведено из использования.";
            return;
        }

        var result = await _import
            .RunAsync(ImportKeyPart, ImportSignaturePart, Passphrase, confirmed: true)
            .ConfigureAwait(true);

        if (!result.Imported)
        {
            ErrorMessage = result.Error;
            return;
        }

        StatusMessage = $"Личность импортирована: {result.Fingerprint}. Прежние устройства выведены из использования.";
        ImportReady = false;
        ImportWarning = null;
        ImportKeyPart = string.Empty;
        ImportSignaturePart = string.Empty;
        await RefreshAsync().ConfigureAwait(true);
    }
}
