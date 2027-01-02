using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Limits;
using Roy.Core.Media;
using Roy.Core.Spelling;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Редактор новости (CO-01…CO-04): текст, вложения и макет медиаредактора (§9.7).
/// </summary>
public sealed partial class ComposeViewModel : ViewModelBase
{
    private readonly PublishTextPost _publish;
    private readonly PublishMediaPost? _publishMedia;
    private readonly IFilePicker? _picker;
    private readonly Func<Task>? _onPublished;
    private readonly Action? _onCancel;

    [ObservableProperty]
    private string _text = string.Empty;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>
    /// Итог публикации: профиль ролика и затраченное время (§10.1, AC-22).
    /// </summary>
    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>
    /// Разрешены ли комментарии к новости (CM-03): автор может закрыть их,
    /// признак подписывается вместе с текстом новости.
    /// </summary>
    [ObservableProperty]
    private bool _allowComments = true;

    /// <summary>Открыт медиаредактор (§9.7: панель экрана «Новая новость»).</summary>
    [ObservableProperty]
    private bool _isEditorOpen;

    /// <summary>Редактируемое вложение.</summary>
    [ObservableProperty]
    private AttachmentItem? _editing;

    /// <summary>
    /// Показан ли выбор обрезки ролика длиннее трёх минут (MD-17, AC-20):
    /// публикация не усекается молча, пользователь решает сам.
    /// </summary>
    [ObservableProperty]
    private bool _showTrimConfirm;

    /// <summary>Вопрос об обрезке с названием ролика и его длительностью.</summary>
    [ObservableProperty]
    private string _trimConfirmText = string.Empty;

    public ComposeViewModel(
        PublishTextPost publish,
        ISpellChecker spellChecker,
        Func<Task>? onPublished = null,
        Action? onCancel = null,
        PublishMediaPost? publishMedia = null,
        IFilePicker? picker = null,
        IUserSpellDictionary? userWords = null)
    {
        _publish = publish;
        _publishMedia = publishMedia;
        _picker = picker;
        _onPublished = onPublished;
        _onCancel = onCancel;
        Spell = new SpellCheckSession(spellChecker, userWords);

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

    /// <summary>«В словарь»: слово перестаёт считаться опечаткой (P1, AC-12).</summary>
    [RelayCommand]
    private async Task AddWordToDictionaryAsync()
    {
        await Spell.AddToDictionaryAsync(Spell.SelectedIssue).ConfigureAwait(true);
    }

    /// <summary>Вложения новости: до 5 фото и 1 видео (§4.4, CO-01).</summary>
    public ObservableCollection<AttachmentItem> Attachments { get; } = [];

    /// <summary>
    /// Добавление фото: системный выборщик файлов (§9.7).
    /// </summary>
    [RelayCommand]
    private async Task AddPhotoAsync()
    {
        if (Attachments.Count(a => !a.IsVideo) >= ProtocolLimits.MaxPhotosPerPost)
        {
            ErrorMessage = $"Не больше {ProtocolLimits.MaxPhotosPerPost} фото в посте (§4.4).";
            return;
        }

        ErrorMessage = null;

        var picked = await PickAsync(video: false).ConfigureAwait(true);
        if (picked.Count == 0)
        {
            return;
        }

        foreach (var file in picked)
        {
            var index = 1 + Attachments.Count(a => !a.IsVideo);
            Attachments.Add(new AttachmentItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = file.Name,
                Content = file.Content,
            });
        }
    }

    /// <summary>Добавление видео: не больше одного (§4.4, CO-01).</summary>
    [RelayCommand]
    private async Task AddVideoAsync()
    {
        if (Attachments.Any(a => a.IsVideo))
        {
            ErrorMessage = $"Не больше {ProtocolLimits.MaxVideosPerPost} видео в посте (§4.4).";
            return;
        }

        ErrorMessage = null;

        var picked = await PickAsync(video: true).ConfigureAwait(true);
        if (picked.Count == 0)
        {
            return;
        }

        var file = picked[0];

        // Исходник проверяется до открытия редактора (§5.8, шаг 2, ME-07):
        // неподдерживаемый или повреждённый файл в редактор не попадает.
        var sourceCheck = MediaValidator.ValidateVideoSource(file.Content);
        if (!sourceCheck.Accepted)
        {
            ErrorMessage = sourceCheck.Error ?? "Файл не прошёл проверку.";
            return;
        }

        var duration = ReadDuration(file.Content);

        Attachments.Add(new AttachmentItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = file.Name,
            Content = file.Content,
            IsVideo = true,
            TrimEnd = duration,
            Duration = duration,
        });
    }

    /// <summary>
    /// Длительность ролика по контейнеру WebM (§5.7): редактор показывает
    /// настоящую длительность файла, а не условные тридцать секунд.
    ///
    /// Длительность не обрезается до трёх минут молча: ролик длиннее
    /// публикуется только после обрезки пользователем (MD-17).
    /// </summary>
    private static double ReadDuration(byte[] content)
    {
        var demuxer = new WebmDemuxer();
        if (!demuxer.TryStart(content))
        {
            return 30;
        }

        demuxer.Append(content);
        var timeline = demuxer.Build();

        if (timeline.DurationMs <= 0)
        {
            return 30;
        }

        return timeline.DurationMs / 1000d;
    }

    /// <summary>Выбор файла системным диалогом; без диалога вложение остаётся макетом.</summary>
    private async Task<IReadOnlyList<PickedFile>> PickAsync(bool video)
    {
        if (_picker is null)
        {
            ErrorMessage = "Выбор файла на этой платформе пока не подключён.";
            return [];
        }

        try
        {
            return await _picker.PickAsync(video).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = "Файл не выбран: " + ex.Message;
            return [];
        }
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
        StatusMessage = null;

        // Ролик длиннее трёх минут публикуется только после обрезки (MD-17, AC-20):
        // пользователю предлагается выбор, а не тихое усечение.
        var longVideo = Attachments.FirstOrDefault(item => item.IsVideo && item.Content is not null && VideoLength(item) > MaxVideoSeconds);
        if (longVideo is not null)
        {
            ShowTrimConfirm = true;
            TrimConfirmText = $"«{longVideo.Name}» — {VideoLength(longVideo):0.0} с. "
                + $"Ролик длиннее трёх минут публикуется только после обрезки. Обрезать до трёх минут?";
            return;
        }

        await PublishCoreAsync().ConfigureAwait(true);
    }

    /// <summary>Обрезка ролика до трёх минут и публикация (MD-17, AC-20).</summary>
    [RelayCommand]
    private async Task TrimAndPublishAsync()
    {
        var longVideo = Attachments.FirstOrDefault(item => item.IsVideo && item.Content is not null && VideoLength(item) > MaxVideoSeconds);
        if (longVideo is not null)
        {
            longVideo.TrimStart = 0;
            longVideo.TrimEnd = MaxVideoSeconds;
        }

        ShowTrimConfirm = false;
        await PublishCoreAsync().ConfigureAwait(true);
    }

    /// <summary>Отмена публикации: ролик остаётся длинным, новость не выходит.</summary>
    [RelayCommand]
    private void CancelTrim() => ShowTrimConfirm = false;

    /// <summary>Длина ролика после обрезки, секунды.</summary>
    private static double VideoLength(AttachmentItem item) => Math.Max(0, item.TrimEnd - item.TrimStart);

    /// <summary>Предел длительности ролика в публикации, секунды (§4.4, MD-17).</summary>
    private static double MaxVideoSeconds => MediaLimits.MaxVideoDurationMs / 1000d;

    private async Task PublishCoreAsync()
    {
        try
        {
            var sources = new List<MediaSource>();

            foreach (var attachment in Attachments)
            {
                if (attachment.Content is null)
                {
                    continue;
                }

                if (attachment.IsVideo)
                {
                    // Видео: правка кадра (кадрирование и поворот) и обрезка
                    // по времени с отключением звука (ME-01…ME-05, ME-04).
                    sources.Add(new MediaSource(attachment.Content, attachment.ToEdit(), attachment.ToVideoEdit()));
                    continue;
                }

                // Фото: правки кадра применяются до конвертации (ME-01…ME-05).
                sources.Add(new MediaSource(attachment.Content, attachment.ToEdit()));
            }

            if (sources.Count > 0 && _publishMedia is not null)
            {
                // Публикация с медиа: фото и видео идут одним пакетом (§5.7).
                var result = await _publishMedia.RunAsync(Text, sources, AllowComments).ConfigureAwait(true);
                if (!result.Published)
                {
                    ErrorMessage = result.Error;
                    return;
                }

                StatusMessage = DescribeResult(result);
            }
            else
            {
                await _publish.RunAsync(Text, AllowComments).ConfigureAwait(true);
            }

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

    /// <summary>
    /// Итог публикации словами: «Ролик сконвертирован в 720p за 1 мин 12 с» (§10.1, AC-22).
    /// </summary>
    private static string DescribeResult(PublishMediaResult result)
    {
        if (!string.IsNullOrEmpty(result.VideoProfile))
        {
            return $"Ролик сконвертирован в {result.VideoProfile} за "
                + $"{VideoBudget.DescribeElapsed(result.VideoElapsedMs)}; "
                + $"пост опубликован за {VideoBudget.DescribeElapsed(result.ElapsedMs)}.";
        }

        return $"Пост опубликован за {VideoBudget.DescribeElapsed(result.ElapsedMs)}.";
    }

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
