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
/// Экран «Команда» (AU-06): участники и их роли, описание прав, поле приглашения и QR
/// для «Моего канала»; состав авторов других каналов доступен для просмотра.
/// </summary>
public sealed partial class TeamViewModel : ViewModelBase
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly CreateAuthorInvite _createInvite;
    private readonly Action? _onClose;

    [ObservableProperty]
    private string _selectedChannelId = string.Empty;

    [ObservableProperty]
    private string _selectedChannelName = string.Empty;

    /// <summary>Одноразовая ссылка-приглашение автора (AU-03).</summary>
    [ObservableProperty]
    private string? _inviteLink;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    public TeamViewModel(
        ILocalStore store,
        IIdentityVault vault,
        CreateAuthorInvite createInvite,
        Action? onClose = null)
    {
        _store = store;
        _vault = vault;
        _createInvite = createInvite;
        _onClose = onClose;
    }

    public ObservableCollection<ChannelOption> Channels { get; } = [];

    public ObservableCollection<TeamMemberRow> Members { get; } = [];

    /// <summary>Описание прав ролей (AU-02).</summary>
    public ObservableCollection<RightRow> Rights { get; } =
    [
        new RightRow(ManifestRoles.Owner, "Публикует, управляет составом и ролями, приглашает и исключает авторов"),
        new RightRow(ManifestRoles.Admin, "Публикует, приглашает и исключает авторов"),
        new RightRow(ManifestRoles.Author, "Только публикует"),
    ];

    [RelayCommand]
    public async Task RefreshAsync()
    {
        Channels.Clear();
        Members.Clear();
        InviteLink = null;

        var identity = await _vault.GetOrCreateAsync().ConfigureAwait(true);

        foreach (var channelId in await _store.LoadSubscribedChannelsAsync().ConfigureAwait(true))
        {
            var manifest = await _store.LoadManifestAsync(channelId).ConfigureAwait(true);
            var name = manifest?.Name ?? channelId;

            Channels.Add(new ChannelOption(channelId, name, string.Equals(channelId, identity.ChannelId, StringComparison.Ordinal)));

            if (string.IsNullOrEmpty(SelectedChannelId))
            {
                SelectedChannelId = channelId;
            }
        }

        if (Channels.Count == 0)
        {
            SelectedChannelId = identity.ChannelId;
            Channels.Add(new ChannelOption(identity.ChannelId, "Мой канал", true));
        }

        await LoadMembersAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SelectChannelAsync(ChannelOption option)
    {
        SelectedChannelId = option.ChannelId;
        await LoadMembersAsync().ConfigureAwait(true);
    }

    /// <summary>Одноразовая ссылка-приглашение автора для «Моего канала» (AU-03, AU-06).</summary>
    [RelayCommand]
    private async Task CreateInviteAsync()
    {
        ErrorMessage = null;
        StatusMessage = null;
        InviteLink = null;

        var identity = await _vault.GetOrCreateAsync().ConfigureAwait(true);
        var result = await _createInvite.RunAsync(identity.ChannelId).ConfigureAwait(true);

        if (!result.Created)
        {
            ErrorMessage = result.Error;
            return;
        }

        InviteLink = result.Link;
        StatusMessage = $"Ссылка действительна до {result.ExpiresAt.ToLocalTime():HH:mm dd.MM}. Одна активация — одно устройство.";
    }

    [RelayCommand]
    private void Close() => _onClose?.Invoke();

    private async Task LoadMembersAsync()
    {
        Members.Clear();

        var manifest = await _store.LoadManifestAsync(SelectedChannelId).ConfigureAwait(true);
        SelectedChannelName = manifest?.Name ?? SelectedChannelId;

        if (manifest is null)
        {
            return;
        }

        foreach (var author in manifest.Authors)
        {
            Members.Add(new TeamMemberRow(
                author.Ed25519PublicKey,
                author.Role,
                RoleName(author.Role),
                string.Equals(author.Ed25519PublicKey, manifest.Owner.Ed25519PublicKey, StringComparison.Ordinal)));
        }
    }

    private static string RoleName(string role)
        => role switch
        {
            ManifestRoles.Owner => "Владелец",
            ManifestRoles.Admin => "Администратор",
            ManifestRoles.Author => "Автор",
            _ => role,
        };
}

/// <summary>Канал в списке команды.</summary>
public sealed class ChannelOption
{
    public ChannelOption(string channelId, string name, bool isOwn)
    {
        ChannelId = channelId;
        Name = name;
        IsOwn = isOwn;
    }

    public string ChannelId { get; }

    public string Name { get; }

    public bool IsOwn { get; }

    public string Label => IsOwn ? Name + " (мой)" : Name;
}

/// <summary>Участник команды: ключ, роль и права.</summary>
public sealed class TeamMemberRow
{
    public TeamMemberRow(string key, string role, string roleName, bool isOwner)
    {
        Key = key;
        Role = role;
        RoleName = roleName;
        IsOwner = isOwner;
    }

    public string Key { get; }

    public string Role { get; }

    public string RoleName { get; }

    public bool IsOwner { get; }

    public string ShortKey => Key.Length <= 20 ? Key : Key[..20] + "…";
}

/// <summary>Описание прав роли (AU-02).</summary>
public sealed class RightRow
{
    public RightRow(string role, string description)
    {
        Role = role;
        Description = description;
    }

    public string Role { get; }

    public string Description { get; }
}
