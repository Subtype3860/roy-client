using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Feed;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Media;
using Roy.Core.Protocol;

namespace Roy.Ui.ViewModels;

public sealed partial class FeedViewModel : ViewModelBase
{
    private readonly ReadFeed _readFeed;
    private readonly Func<string, string, string, bool, Task>? _openComments;
    private readonly Func<MediaAttachment, string, WebmPlayerViewModel>? _playerFactory;

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private bool _isMyChannelOnly;

    /// <summary>Фильтр по каналу из навигации широкой раскладки (§9.6).</summary>
    [ObservableProperty]
    private string? _channelFilter;

    public FeedViewModel(
        ReadFeed readFeed,
        Func<string, string, string, bool, Task>? openComments = null,
        Func<MediaAttachment, string, WebmPlayerViewModel>? playerFactory = null)
    {
        _readFeed = readFeed;
        _openComments = openComments;
        _playerFactory = playerFactory;
    }

    public ObservableCollection<PostItem> Items { get; } = [];

    /// <summary>Идентификатор личного канала — для фильтра «Мой канал» (CH-06).</summary>
    public string MyChannelId { get; set; } = string.Empty;

    /// <summary>Фильтр ленты: «Все» или только личный канал.</summary>
    public string ActiveFilter => IsMyChannelOnly ? "my" : "all";

    [RelayCommand]
    public async Task RefreshAsync()
    {
        Items.Clear();
        var feed = await _readFeed
            .RunAsync(IsMyChannelOnly ? MyChannelId : ChannelFilter)
            .ConfigureAwait(true);

        foreach (var item in feed)
        {
            var post = PostItem.From(item);

            // Встроенный плеер для видео: внешний плеер не открывается (PL-01).
            var video = item.Video;
            if (video is not null && _playerFactory is not null)
            {
                var player = _playerFactory(video, item.ChannelId);
                post.Player = player;
                await player.InitializeAsync().ConfigureAwait(true);
            }

            Items.Add(post);
        }

        IsEmpty = Items.Count == 0;
        OnPropertyChanged(nameof(ActiveFilter));
    }

    [RelayCommand]
    private async Task ShowAllAsync()
    {
        IsMyChannelOnly = false;
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ShowMyChannelAsync()
    {
        IsMyChannelOnly = true;
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Открытие экрана комментариев к новости (FE-03).</summary>
    [RelayCommand]
    private Task OpenCommentsAsync(PostItem item)
        => _openComments is null
            ? Task.CompletedTask
            : _openComments(item.ChannelId, item.EventId, item.Text, item.AllowComments);
}

/// <summary>Пост в ленте: текст, автор, время и цвет идентикона (§9.2).</summary>
public sealed class PostItem
{
    public required string EventId { get; init; }

    public required string ChannelId { get; init; }

    public required string ChannelName { get; init; }

    public required string AuthorFingerprint { get; init; }

    public required string Text { get; init; }

    public required string TimeLabel { get; init; }

    public required bool SuspiciousTime { get; init; }

    public required string AccentColor { get; init; }

    public required int CommentCount { get; init; }

    /// <summary>Разрешены ли комментарии к новости (CM-03).</summary>
    public required bool AllowComments { get; init; }

    /// <summary>Встроенный плеер видео (PL-01); null — видео в посте нет.</summary>
    public WebmPlayerViewModel? Player { get; set; }

    /// <summary>Показывается ли плеер в карточке поста.</summary>
    public bool HasPlayer => Player is not null;

    public string CommentLabel => CommentCount == 0 ? "Комментарии" : CommentCount.ToString();

    public static PostItem From(FeedItem item) => new()
    {
        EventId = item.EventId,
        ChannelId = item.ChannelId,
        ChannelName = item.ChannelName,
        AuthorFingerprint = item.AuthorFingerprint,
        Text = item.Text,
        TimeLabel = item.TimeLabel,
        SuspiciousTime = item.SuspiciousTime,
        AccentColor = AccentFor(item.AuthorFingerprint),
        CommentCount = item.CommentCount,
        AllowComments = item.AllowComments,
    };

    /// <summary>Идентикон identicon-v1 считается из публичного ключа автора (§1.3).</summary>
    private static string AccentFor(string fingerprint)
    {
        try
        {
            var body = fingerprint.StartsWith(KeyFingerprint.Prefix, StringComparison.Ordinal)
                ? fingerprint[KeyFingerprint.Prefix.Length..]
                : fingerprint;

            return Identicon.FromPublicKey(Hashing.Base32Decode(body)).ForegroundHex;
        }
        catch (FormatException)
        {
            return "#FF4500";
        }
    }
}
