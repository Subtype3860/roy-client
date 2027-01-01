using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Limits;
using Roy.Core.Spelling;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Редактор новости (CO-01…CO-04): текст, вложения и макет медиаредактора (§9.7).
/// </summary>
public sealed partial class ComposeViewModel : ViewModelBase
{
    private readonly PublishTextPost _publish;
    private readonly Func<Task>? _onPublished;
    private readonly Action? _onCancel;

    [ObservableProperty]
    private string _text = string.Empty;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>Открыт медиаредактор (§9.7: панель экрана «Новая новость»).</summary>
    [ObservableProperty]
    private bool _isEditorOpen;

    /// <summary>Редактируемое вложение.</summary>
    [ObservableProperty]
    private AttachmentItem? _editing;

    public ComposeViewModel(
        PublishTextPost publish,
        ISpellChecker spellChecker,
        Func<Task>? onPublished = null,
        Action? onCancel = null)
    {
        _publish = publish;
        _onPublished = onPublished;
        _onCancel = onCancel;
        Spell = new SpellCheckSession(spellChecker);

        Editor = new MediaEditorViewModel
        {
            OnApply = ApplyEdit,
            OnCancel = CloseEditor,
        };
    }

    public MediaEditorViewModel Editor { get; }

    /// <summary>Проверка орфографии текста новости (CO-07, AC-12).</summary>
    public SpellCheckSession Spell { get; }

    /// <summary>Проверка орфографии запускается после изменения текста (SP-01).</summary>
    partial void OnTextChanged(string value) => _ = Spell.ScheduleAsync(value);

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

        Text = SpellCheckSession.Replace(Text, issue, suggestion);
        Spell.SelectedIssue = null;
    }

    /// <summary>Вложения новости: до 5 фото и 1 видео (§4.4, CO-01).</summary>
    public ObservableCollection<AttachmentItem> Attachments { get; } = [];

    /// <summary>
    /// Добавление фото. Этап 1 — макет: системный picker подключается вместе с
    /// платформенными головами (этап 2, §5.8).
    /// </summary>
    [RelayCommand]
    private void AddPhoto()
    {
        if (Attachments.Count(a => !a.IsVideo) >= ProtocolLimits.MaxPhotosPerPost)
        {
            ErrorMessage = $"Не больше {ProtocolLimits.MaxPhotosPerPost} фото в посте (§4.4).";
            return;
        }

        ErrorMessage = null;
        var index = 1 + Attachments.Count(a => !a.IsVideo);
        Attachments.Add(new AttachmentItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"photo-{index}.jpg",
        });
    }

    /// <summary>Добавление видео: не больше одного (§4.4, CO-01).</summary>
    [RelayCommand]
    private void AddVideo()
    {
        if (Attachments.Any(a => a.IsVideo))
        {
            ErrorMessage = $"Не больше {ProtocolLimits.MaxVideosPerPost} видео в посте (§4.4).";
            return;
        }

        ErrorMessage = null;
        Attachments.Add(new AttachmentItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "video-1.webm",
            IsVideo = true,
            TrimEnd = 30,
            Duration = 30,
        });
    }

    [RelayCommand]
    private void RemoveAttachment(AttachmentItem item)
    {
        Attachments.Remove(item);

        if (ReferenceEquals(Editing, item))
        {
            CloseEditor();
        }
    }

    /// <summary>Открытие медиаредактора для вложения (ME-01).</summary>
    [RelayCommand]
    private void EditAttachment(AttachmentItem item)
    {
        Editing = item;
        Editor.Load(item);
        IsEditorOpen = true;
    }

    [RelayCommand]
    private async Task PublishAsync()
    {
        ErrorMessage = null;
        try
        {
            await _publish.RunAsync(Text).ConfigureAwait(true);
            Text = string.Empty;
            Attachments.Clear();
            CloseEditor();

            if (_onPublished is not null)
            {
                await _onPublished().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void Cancel() => _onCancel?.Invoke();

    private void ApplyEdit(AttachmentItem item)
    {
        Editor.ApplyTo(item);
        CloseEditor();
    }

    private void CloseEditor()
    {
        IsEditorOpen = false;
        Editing = null;
    }
}
