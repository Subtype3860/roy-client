using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Identity;
using Roy.Core.Protocol;
using Roy.Core.Spelling;

namespace Roy.Ui.ViewModels;

/// <summary>Экран комментариев к новости (CM-01, CM-02).</summary>
public sealed partial class CommentsViewModel : ViewModelBase
{
    private readonly ReadComments _readComments;
    private readonly PublishComment _publishComment;
    private readonly Action? _onClose;

    private string _postId = string.Empty;
    private string _channelId = string.Empty;
    private string _postText = string.Empty;

    [ObservableProperty]
    private string _input = string.Empty;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _isEmpty = true;

    /// <summary>
    /// Разрешено ли писать комментарии: автор новости может закрыть их (CM-03).
    /// При закрытых комментариях поле ввода скрывается, список остаётся доступным.
    /// </summary>
    [ObservableProperty]
    private bool _canComment = true;

    public CommentsViewModel(
        ReadComments readComments,
        PublishComment publishComment,
        ISpellChecker spellChecker,
        Action? onClose = null,
        IUserSpellDictionary? userWords = null)
    {
        _readComments = readComments;
        _publishComment = publishComment;
        _onClose = onClose;
        Spell = new SpellCheckSession(spellChecker, userWords);
    }

    /// <summary>Проверка орфографии комментария (CM-06, AC-12).</summary>
    public SpellCheckSession Spell { get; }

    /// <summary>Проверка орфографии запускается после ввода комментария (SP-01).</summary>
    partial void OnInputChanged(string value) => _ = Spell.ScheduleAsync(value);

    /// <summary>Выбрано слово с опечаткой: показываем подсказки (AC-12).</summary>
    [RelayCommand]
    private void SelectIssue(SpellIssue issue) => Spell.SelectedIssue = issue;

    /// <summary>«Заменить»: слово заменяется выбранным вариантом (AC-12).</summary>
    [RelayCommand]
    private void ReplaceSuggestion(string suggestion)
    {
        var issue = Spell.SelectedIssue;
        if (issue is null || string.IsNullOrEmpty(suggestion))
        {
            return;
        }

        Input = SpellCheckSession.Replace(Input, issue, suggestion);
        Spell.SelectedIssue = null;
    }

    /// <summary>«В словарь»: слово перестаёт считаться опечаткой (P1, AC-12).</summary>
    [RelayCommand]
    private async Task AddWordToDictionaryAsync()
    {
        await Spell.AddToDictionaryAsync(Spell.SelectedIssue).ConfigureAwait(true);
    }

    public ObservableCollection<CommentRow> Items { get; } = [];

    /// <summary>Текст новости, к которой открыт экран (карточка поста).</summary>
    public string PostText
    {
        get => _postText;
        private set => SetProperty(ref _postText, value);
    }

    public async Task OpenAsync(string channelId, string postId, string postText, bool allowComments = true)
    {
        _channelId = channelId;
        _postId = postId;
        PostText = postText;
        CanComment = allowComments;
        await RefreshAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        Items.Clear();
        var comments = await _readComments.RunAsync(_channelId, _postId).ConfigureAwait(true);
        foreach (var comment in comments)
        {
            Items.Add(CommentRow.From(comment));
        }

        IsEmpty = Items.Count == 0;
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        ErrorMessage = null;

        if (!CanComment)
        {
            ErrorMessage = "Комментарии к этой новости закрыты автором (CM-03).";
            return;
        }
        try
        {
            await _publishComment.RunInChannelAsync(_postId, Input, _channelId).ConfigureAwait(true);
            Input = string.Empty;
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void Close() => _onClose?.Invoke();
}

/// <summary>Строка комментария: автор, время, признак «автор канала» (§9.2, экран 03).</summary>
public sealed class CommentRow
{
    public required string AuthorLabel { get; init; }

    public required string Text { get; init; }

    public required string TimeLabel { get; init; }

    public required bool IsChannelAuthor { get; init; }

    public required string AccentColor { get; init; }

    public static CommentRow From(CommentItem item) => new()
    {
        AuthorLabel = item.AuthorFingerprint,
        Text = item.Text,
        TimeLabel = item.CreatedAt.ToLocalTime().ToString("d MMM yyyy, HH:mm"),
        IsChannelAuthor = item.IsChannelAuthor,
        AccentColor = AccentFor(item.AuthorFingerprint),
    };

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
