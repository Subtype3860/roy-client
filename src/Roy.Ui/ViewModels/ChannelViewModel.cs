using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Media;
using Roy.Core.Protocol;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Экран «Канал» (экран 06, §9.2): обложка и описание канала, состав авторов,
/// последние новости, подписка и блокировка с её последствиями.
/// </summary>
public sealed partial class ChannelViewModel : ViewModelBase
{
    private readonly ILocalStore _store;
    private readonly IIdentityVault _vault;
    private readonly ReadFeed _readFeed;
    private readonly UnsubscribeChannel _unsubscribe;
    private readonly BlockChannel _blocks;
    private readonly MediaPolicyEngine _policy;
    private readonly Func<ChannelAuthorItem, Task>? _onWrite;
    private readonly Action? _onClose;
    private readonly PublishChannelCover? _publishCover;
    private readonly IMediaCache? _cache;
    private readonly IFilePicker? _picker;

    public ChannelViewModel(
        ILocalStore store,
        IIdentityVault vault,
        ReadFeed readFeed,
        UnsubscribeChannel unsubscribe,
        BlockChannel blocks,
        MediaPolicyEngine policy,
        Func<ChannelAuthorItem, Task>? onWrite = null,
        Action? onClose = null,
        PublishChannelCover? publishCover = null,
        IMediaCache? cache = null,
        IFilePicker? picker = null)
    {
        _store = store;
        _vault = vault;
        _readFeed = readFeed;
        _unsubscribe = unsubscribe;
        _blocks = blocks;
        _policy = policy;
        _onWrite = onWrite;
        _onClose = onClose;
        _publishCover = publishCover;
        _cache = cache;
        _picker = picker;
    }

    /// <summary>Авторы канала и их роли (AU-02).</summary>
    public ObservableCollection<ChannelAuthorItem> Authors { get; } = [];

    /// <summary>
    /// Получатель по умолчанию — владелец канала (DM-01). Если авторов несколько,
    /// выбор остаётся за пользователем: у каждого автора своя кнопка «Написать».
    /// </summary>
    public ChannelAuthorItem? DefaultRecipient { get; private set; }

    /// <summary>Можно ли открыть диалог с владельцем прямо из шапки канала.</summary>
    public bool CanWriteToOwner => DefaultRecipient is not null && _onWrite is not null;

    /// <summary>Последние новости канала (FE-01).</summary>
    public ObservableCollection<ChannelPostItem> Posts { get; } = [];

    [ObservableProperty]
    private string _channelId = string.Empty;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _statsText = string.Empty;

    [ObservableProperty]
    private string _epochText = string.Empty;

    /// <summary>Цвет идентикона канала.</summary>
    [ObservableProperty]
    private string _accentColor = "#FF4500";

    [ObservableProperty]
    private bool _isSubscribed;

    /// <summary>Надпись на кнопке подписки.</summary>
    public string SubscribeLabel => IsSubscribed ? "Отписаться" : "Подписаться";

    /// <summary>Изменилось состояние подписки.</summary>
    partial void OnIsSubscribedChanged(bool value) => OnPropertyChanged(nameof(SubscribeLabel));

    [ObservableProperty]
    private bool _isOwnChannel;

    /// <summary>Открыт лист блокировки канала (экран 09).</summary>
    [ObservableProperty]
    private bool _isBlockSheetOpen;

    /// <summary>Удалить скачанные файлы канала вместе с блокировкой (MD-12).</summary>
    [ObservableProperty]
    private bool _deleteFilesOnBlock = true;

    /// <summary>Объём скачанных файлов канала на устройстве.</summary>
    [ObservableProperty]
    private string _cacheSizeText = string.Empty;

    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>Обложка канала: файл из локального кэша раздачи (§5.11, экран 06).</summary>
    [ObservableProperty]
    private Bitmap? _coverImage;

    /// <summary>Показывается ли обложка.</summary>
    public bool HasCover => CoverImage is not null;

    /// <summary>Обложка изменилась — карточка это видит.</summary>
    partial void OnCoverImageChanged(Bitmap? value) => OnPropertyChanged(nameof(HasCover));

    /// <summary>Загружает канал: манифест, авторы, новости и состояние подписки.</summary>
    public async Task OpenAsync(string channelId)
    {
        ChannelId = channelId;
        Authors.Clear();
        Posts.Clear();

        var manifest = await _store.LoadManifestAsync(channelId).ConfigureAwait(true);
        Name = manifest?.Name ?? channelId;
        Description = string.IsNullOrWhiteSpace(manifest?.Description)
            ? "Канал без описания."
            : manifest!.Description;
        EpochText = manifest is null ? string.Empty : $"эпоха {manifest.Epoch}";
        AccentColor = AccentFor(manifest?.IdenticonSeed ?? channelId);

        if (manifest is not null)
        {
            var listed = new HashSet<string>(StringComparer.Ordinal);

            foreach (var author in manifest.Authors)
            {
                listed.Add(author.Ed25519PublicKey);
                Authors.Add(new ChannelAuthorItem(
                    author.Ed25519PublicKey,
                    author.X25519PublicKey,
                    author.Role,
                    channelId,
                    Name));
            }

            // Владелец доступен для переписки, даже если не указан в списке авторов.
            if (listed.Add(manifest.Owner.Ed25519PublicKey))
            {
                Authors.Add(new ChannelAuthorItem(
                    manifest.Owner.Ed25519PublicKey,
                    manifest.Owner.X25519PublicKey,
                    ManifestRoles.Owner,
                    channelId,
                    Name));
            }

            // Получатель по умолчанию — владелец канала (DM-01).
            DefaultRecipient = Authors.FirstOrDefault(a =>
                string.Equals(a.Role, ManifestRoles.Owner, StringComparison.Ordinal));
        }
        else
        {
            DefaultRecipient = null;
        }

        var subscriptions = await _store.LoadSubscribedChannelsAsync().ConfigureAwait(true);
        IsSubscribed = subscriptions.Contains(channelId, StringComparer.Ordinal);

        var identity = await _vault.LoadAsync().ConfigureAwait(true);
        IsOwnChannel = identity is not null
            && string.Equals(identity.ChannelId, channelId, StringComparison.Ordinal);

        var items = await _readFeed.RunAsync(channelId).ConfigureAwait(true);
        foreach (var item in items.Take(20))
        {
            Posts.Add(new ChannelPostItem(
                item.AuthorFingerprint,
                item.Text,
                item.TimeLabel,
                AccentFor(item.AuthorFingerprint)));
        }

        StatsText = $"{Posts.Count} новостей · {Authors.Count} {AuthorWord(Authors.Count)}";
        CacheSizeText = StorageViewModel.Format(_policy.GetChannelBytes(channelId));

        // Получатель по умолчанию мог измениться — кнопка «Написать» это видит.
        OnPropertyChanged(nameof(DefaultRecipient));
        OnPropertyChanged(nameof(CanWriteToOwner));

        await LoadCoverAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Обложка канала (§5.11, экран 06): файл лежит в локальном кэше раздачи,
    /// сам файл приходит по P2P, в событии — описание раздачи.
    /// </summary>
    private async Task LoadCoverAsync()
    {
        CoverImage?.Dispose();
        CoverImage = null;

        if (_cache is null)
        {
            return;
        }

        var cover = await _store.LoadChannelCoverAsync(ChannelId).ConfigureAwait(true);
        if (cover is null)
        {
            return;
        }

        var json = JsonNode.Parse(cover.AttachmentJson) as JsonObject;
        var attachment = MediaAttachment.FromJson(json);
        var infohash = attachment?.Metainfo?.Infohash;

        if (string.IsNullOrEmpty(infohash))
        {
            return;
        }

        var path = _cache.FilePath(infohash);
        if (path is null)
        {
            return;
        }

        try
        {
            CoverImage = new Bitmap(path);
        }
        catch (Exception)
        {
            // Файл не читается как изображение: обложка просто не показывается.
        }
    }

    /// <summary>Публикация обложки канала: файл выбирается системным диалогом (§9.7).</summary>
    [RelayCommand]
    private async Task SetCoverAsync()
    {
        if (_picker is null || _publishCover is null)
        {
            StatusMessage = "Публикация обложки на этой платформе пока не подключена.";
            return;
        }

        IReadOnlyList<PickedFile> picked;
        try
        {
            picked = await _picker.PickAsync(video: false).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusMessage = "Файл не выбран: " + ex.Message;
            return;
        }

        if (picked.Count == 0)
        {
            return;
        }

        var result = await _publishCover.RunAsync(picked[0].Content).ConfigureAwait(true);
        StatusMessage = result.Published ? "Обложка опубликована." : result.Error;

        await LoadCoverAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Публикация обложки из готового файла (--screen=cover): тем же путём, что и
    /// выбор файла в интерфейсе, — событие channel.cover и раздача файла по P2P.
    /// </summary>
    public async Task<bool> PublishDemoCoverAsync(byte[] image)
    {
        if (_publishCover is null)
        {
            StatusMessage = "Публикация обложки на этой платформе пока не подключена.";
            return false;
        }

        var result = await _publishCover.RunAsync(image).ConfigureAwait(true);
        StatusMessage = result.Published ? "Обложка опубликована." : result.Error;

        await LoadCoverAsync().ConfigureAwait(true);
        return result.Published;
    }

    /// <summary>Подписка или отписка: новости канала появляются или исчезают из ленты (CH-08).</summary>
    [RelayCommand]
    private async Task ToggleSubscriptionAsync()
    {
        if (IsSubscribed)
        {
            await _unsubscribe.RunAsync(ChannelId).ConfigureAwait(true);
            StatusMessage = $"Подписка на «{Name}» отменена. Сохранённые данные не удалены.";
        }
        else
        {
            await _store.SubscribeAsync(ChannelId).ConfigureAwait(true);
            StatusMessage = $"Вы подписаны на «{Name}»: новости появятся в ленте.";
        }

        await OpenAsync(ChannelId).ConfigureAwait(true);
    }

    /// <summary>Личный диалог с автором канала (DM-01, экран 07).</summary>
    [RelayCommand]
    private async Task WriteToAuthorAsync(ChannelAuthorItem author)
    {
        if (_onWrite is null)
        {
            return;
        }

        await _onWrite(author).ConfigureAwait(true);
    }

    /// <summary>
    /// Личный диалог с владельцем канала: получатель по умолчанию, когда авторов
    /// несколько (DM-01). У каждого автора остаётся своя кнопка «Написать».
    /// </summary>
    [RelayCommand]
    private async Task WriteToOwnerAsync()
    {
        if (_onWrite is null || DefaultRecipient is null)
        {
            return;
        }

        await _onWrite(DefaultRecipient).ConfigureAwait(true);
    }

    /// <summary>Открыть лист блокировки (экран 09).</summary>
    [RelayCommand]
    private void OpenBlockSheet() => IsBlockSheetOpen = true;

    /// <summary>Закрыть лист блокировки.</summary>
    [RelayCommand]
    private void CloseBlockSheet() => IsBlockSheetOpen = false;

    /// <summary>
    /// Блокировка канала: посты и комментарии исчезают, медиа не скачивается и не
    /// раздаётся, скачанные файлы удаляются по выбору (CH-08, MD-12).
    /// </summary>
    [RelayCommand]
    private async Task BlockAsync()
    {
        long freed = 0;
        if (DeleteFilesOnBlock)
        {
            freed = await _policy.RemoveChannelFilesAsync(ChannelId).ConfigureAwait(true);
        }

        await _blocks.RunAsync(BlockKinds.Channel, ChannelId).ConfigureAwait(true);
        IsBlockSheetOpen = false;
        StatusMessage = freed > 0
            ? $"Канал «{Name}» заблокирован. Удалено файлов, освобождено {StorageViewModel.Format(freed)}."
            : $"Канал «{Name}» заблокирован.";

        await OpenAsync(ChannelId).ConfigureAwait(true);
    }

    [RelayCommand]
    private void Close() => _onClose?.Invoke();

    /// <summary>Согласование слова «автор» с числом.</summary>
    private static string AuthorWord(int count)
        => count % 10 == 1 && count % 100 != 11
            ? "автор"
            : count % 10 >= 2 && count % 10 <= 4 && (count % 100 < 10 || count % 100 >= 20)
                ? "автора"
                : "авторов";

    private static string AccentFor(string seed)
    {
        try
        {
            var body = seed.StartsWith(KeyFingerprint.Prefix, StringComparison.Ordinal)
                ? seed[KeyFingerprint.Prefix.Length..]
                : seed;

            return Identicon.FromPublicKey(Hashing.Base32Decode(body)).ForegroundHex;
        }
        catch (FormatException)
        {
            return "#FF4500";
        }
    }
}

/// <summary>Автор канала на экране «Канал»: ключ и роль.</summary>
public sealed class ChannelAuthorItem
{
    public ChannelAuthorItem(
        string ed25519Key,
        string x25519Key,
        string role,
        string channelId,
        string channelName)
    {
        Ed25519PublicKey = ed25519Key;
        X25519PublicKey = x25519Key;
        Role = role;
        ChannelId = channelId;
        ChannelName = channelName;
    }

    public string Ed25519PublicKey { get; }

    /// <summary>Ключ X25519 автора: нужен, чтобы зашифровать конверт (DM-02).</summary>
    public string X25519PublicKey { get; }

    public string Role { get; }

    /// <summary>Канал, в котором состоит автор.</summary>
    public string ChannelId { get; }

    /// <summary>Название канала: показывается в шапке диалога.</summary>
    public string ChannelName { get; }

    public string ShortKey => Ed25519PublicKey.Length <= 18
        ? Ed25519PublicKey
        : Ed25519PublicKey[..18] + "…";

    /// <summary>Подпись собеседника в шапке диалога.</summary>
    public string DisplayName => "Автор " + ShortKey;

    public string RoleLabel => Role switch
    {
        ManifestRoles.Owner => "владелец",
        ManifestRoles.Admin => "администратор",
        _ => "автор",
    };
}

/// <summary>Новость на экране «Канал»: автор, время и текст.</summary>
public sealed class ChannelPostItem
{
    public ChannelPostItem(string author, string text, string timeLabel, string accentColor)
    {
        Author = author;
        Text = text;
        TimeLabel = timeLabel;
        AccentColor = accentColor;
    }

    public string Author { get; }

    public string Text { get; }

    public string TimeLabel { get; }

    public string AccentColor { get; }

    public string AuthorLabel => Author.Length <= 18 ? Author : Author[..18] + "…";
}
