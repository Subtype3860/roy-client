using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Экран «Каналы»: подключение по инвайту, «Мой канал», состав авторов, одноразовые
/// приглашения и блокировки (CH-06, AU-02, AU-03, CH-08, экран 04).
/// </summary>
public sealed partial class ChannelsViewModel : ViewModelBase
{
    private readonly AcceptInvite _acceptInvite;
    private readonly UnsubscribeChannel _unsubscribe;
    private readonly ReadFeed _readFeed;
    private readonly CreateAuthorInvite _createAuthorInvite;
    private readonly ManageAuthors _manageAuthors;
    private readonly BlockChannel _blocks;
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly Action? _onClose;
    private readonly Action<string>? _onOpenChannel;

    [ObservableProperty]
    private string _inviteLink = string.Empty;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>Публичный ключ автора: ed25519:…</summary>
    [ObservableProperty]
    private string _authorKey = string.Empty;

    /// <summary>Созданная одноразовая ссылка-приглашение (AU-03).</summary>
    [ObservableProperty]
    private string? _createdInviteLink;

    public ChannelsViewModel(
        AcceptInvite acceptInvite,
        UnsubscribeChannel unsubscribe,
        ReadFeed readFeed,
        CreateAuthorInvite createAuthorInvite,
        ManageAuthors manageAuthors,
        BlockChannel blocks,
        ILocalStore store,
        IIdentityVault vault,
        Action? onClose = null,
        Action<string>? onOpenChannel = null)
    {
        _acceptInvite = acceptInvite;
        _unsubscribe = unsubscribe;
        _readFeed = readFeed;
        _createAuthorInvite = createAuthorInvite;
        _manageAuthors = manageAuthors;
        _blocks = blocks;
        _store = store;
        _vault = vault;
        _onClose = onClose;
        _onOpenChannel = onOpenChannel;
    }

    /// <summary>Открыть карточку канала (экран 06).</summary>
    [RelayCommand]
    private void OpenChannel(ChannelRow row) => _onOpenChannel?.Invoke(row.ChannelId);

    public ObservableCollection<ChannelRow> Subscriptions { get; } = [];

    public ObservableCollection<BlockedRow> Blocked { get; } = [];

    public ObservableCollection<AuthorRow> Authors { get; } = [];

    /// <summary>Идентификатор собственного канала.</summary>
    public string OwnChannelId { get; private set; } = string.Empty;

    /// <summary>Название собственного канала.</summary>
    public string OwnChannelName { get; private set; } = string.Empty;

    /// <summary>Эпоха манифеста собственного канала.</summary>
    public string OwnEpoch { get; private set; } = string.Empty;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        Subscriptions.Clear();
        Blocked.Clear();
        Authors.Clear();

        var identity = await _vault.GetOrCreateAsync().ConfigureAwait(true);
        OwnChannelId = identity.ChannelId;

        var manifest = await _store.LoadManifestAsync(identity.ChannelId).ConfigureAwait(true);
        OwnChannelName = manifest?.Name ?? "Мой канал";
        OwnEpoch = manifest is null ? string.Empty : $"эпоха {manifest.Epoch}";

        if (manifest is not null)
        {
            foreach (var author in manifest.Authors)
            {
                Authors.Add(new AuthorRow(author.Ed25519PublicKey, author.Role));
            }
        }

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync().ConfigureAwait(true))
        {
            var channelManifest = await _store.LoadManifestAsync(channelId).ConfigureAwait(true);
            Subscriptions.Add(new ChannelRow(channelId, channelManifest?.Name ?? channelId));
        }

        foreach (var block in await _store.LoadBlocksAsync().ConfigureAwait(true))
        {
            Blocked.Add(new BlockedRow(block.Kind, block.Target));
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;

        var result = await _acceptInvite.RunAsync(InviteLink).ConfigureAwait(true);
        if (!result.Accepted)
        {
            ErrorMessage = result.Error;
            return;
        }

        StatusMessage = string.Equals(result.Kind, ChannelInvite.KindAuthor, StringComparison.Ordinal)
            ? $"Приглашение автора активировано для «{result.ChannelName}». Ожидаем включения в состав владельцем."
            : $"Канал «{result.ChannelName}» добавлен в подписки.";
        InviteLink = string.Empty;
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task UnsubscribeAsync(ChannelRow row)
    {
        await _unsubscribe.RunAsync(row.ChannelId).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Одноразовая ссылка-приглашение автора (AU-03).</summary>
    [RelayCommand]
    private async Task CreateInviteAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;
        CreatedInviteLink = null;

        var result = await _createAuthorInvite.RunAsync(OwnChannelId).ConfigureAwait(true);
        if (!result.Created)
        {
            ErrorMessage = result.Error;
            return;
        }

        CreatedInviteLink = result.Link;
        StatusMessage = $"Ссылка действительна до {result.ExpiresAt.ToLocalTime():HH:mm dd.MM}. Активация привязывает приглашение к устройству.";
    }

    /// <summary>
    /// Добавить автора в состав канала (AU-02). Принимается и отпечаток Ed25519,
    /// и полный блок публичного ключа устройства: во втором случае в состав
    /// попадает и ключ X25519, без него владелец не сможет зашифровать переписку (DM-02).
    /// </summary>
    [RelayCommand]
    private async Task AddAuthorAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;

        var text = AuthorKey.Trim();
        var block = PublicKeyBlock.Parse(text);

        if (block is null && text.Length > 0 && !text.StartsWith("ed25519:", StringComparison.Ordinal))
        {
            ErrorMessage = "Нужен отпечаток ключа (ed25519:…) или полный блок публичного ключа устройства.";
            return;
        }

        var result = block is null
            ? await _manageAuthors.AddAuthorAsync(OwnChannelId, text, ManifestRoles.Author).ConfigureAwait(true)
            : await _manageAuthors.AddAuthorAsync(OwnChannelId, block.Fingerprint, block.X25519PublicKey, ManifestRoles.Author).ConfigureAwait(true);

        if (!result.Applied)
        {
            ErrorMessage = result.Error;
            return;
        }

        StatusMessage = block is null
            ? $"Автор добавлен. {OwnChannelName}: эпоха {result.Epoch}, авторов {result.Authors}. Переписка с автором недоступна: нужен блок публичного ключа."
            : $"Автор добавлен вместе с ключом X25519. {OwnChannelName}: эпоха {result.Epoch}, авторов {result.Authors}.";
        AuthorKey = string.Empty;
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Исключить автора: новая эпоха манифеста (AU-05).</summary>
    [RelayCommand]
    private async Task ExcludeAuthorAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;

        var result = await _manageAuthors.ExcludeAuthorAsync(OwnChannelId, AuthorKey.Trim()).ConfigureAwait(true);
        if (!result.Applied)
        {
            ErrorMessage = result.Error;
            return;
        }

        StatusMessage = $"Автор исключён. {OwnChannelName}: эпоха {result.Epoch}.";
        AuthorKey = string.Empty;
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Заблокировать канал: скрытие, запрет загрузки, сидирования и ретрансляции (CH-08).</summary>
    [RelayCommand]
    private async Task BlockAsync(ChannelRow row)
    {
        await _blocks.RunAsync(BlockKinds.Channel, row.ChannelId).ConfigureAwait(true);
        StatusMessage = $"Канал «{row.Name}» заблокирован.";
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task UnblockAsync(BlockedRow row)
    {
        await _blocks.RemoveAsync(row.Kind, row.Target).ConfigureAwait(true);
        StatusMessage = "Блокировка снята.";
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void Close() => _onClose?.Invoke();
}

/// <summary>Строка подписки: идентификатор и название канала.</summary>
public sealed class ChannelRow
{
    public ChannelRow(string channelId, string name)
    {
        ChannelId = channelId;
        Name = name;
    }

    public string ChannelId { get; }

    public string Name { get; }

    public string ShortId => ChannelId.Length <= 20 ? ChannelId : ChannelId[..20] + "…";
}

/// <summary>Автор канала и его роль (AU-02).</summary>
public sealed class AuthorRow
{
    public AuthorRow(string key, string role)
    {
        Key = key;
        Role = role;
    }

    public string Key { get; }

    public string Role { get; }

    public string ShortKey => Key.Length <= 20 ? Key : Key[..20] + "…";
}

/// <summary>Заблокированная цель (CH-08).</summary>
public sealed class BlockedRow
{
    public BlockedRow(string kind, string target)
    {
        Kind = kind;
        Target = target;
    }

    public string Kind { get; }

    public string Target { get; }

    public string Label => Kind == BlockKinds.Channel ? "Канал" : Kind == BlockKinds.Author ? "Автор" : "Пир";
}
