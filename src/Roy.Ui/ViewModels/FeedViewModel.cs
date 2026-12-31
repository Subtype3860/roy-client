using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Feed;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Protocol;

namespace Roy.Ui.ViewModels;

public sealed partial class FeedViewModel : ViewModelBase
{
    private readonly ReadFeed _readFeed;
    private readonly Func<string, string, string, Task>? _openComments;

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private bool _isMyChannelOnly;

    /// <summary>Фильтр по каналу из навигации широкой раскладки (§9.6).</summary>
    [ObservableProperty]
    private string? _channelFilter;

    public FeedViewModel(ReadFeed readFeed, Func<string, string, string, Task>? openComments = null)
    {
        _readFeed = readFeed;
        _openComments = openComments;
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
            Items.Add(PostItem.From(item));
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
            : _openComments(item.ChannelId, item.EventId, item.Text);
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
            return "#C9F36C";
        }
    }
}
