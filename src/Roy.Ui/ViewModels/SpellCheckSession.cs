using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Roy.Application.Abstractions;
using Roy.Core.Spelling;

namespace Roy.Ui.ViewModels;

/// <summary>
/// Состояние проверки орфографии для поля ввода (§6.11, AC-12):
/// опечатки находятся с задержкой, подсказки готовятся локально.
/// </summary>
public sealed partial class SpellCheckSession : ViewModelBase
{
    /// <summary>Задержка перед проверкой: ввод не должен подтормаживать (§10.1).</summary>
    public const int DebounceMilliseconds = 250;

    private readonly ISpellChecker _checker;
    private readonly IUserSpellDictionary? _userWords;
    private CancellationTokenSource? _pending;

    public SpellCheckSession(ISpellChecker checker, IUserSpellDictionary? userWords = null)
    {
        _checker = checker;
        _userWords = userWords;
    }

    /// <summary>Доступен ли пользовательский словарь: слова можно добавлять (P1, AC-12).</summary>
    public bool CanAddToDictionary => _userWords is not null;

    /// <summary>Найденные опечатки в текущем тексте.</summary>
    public ObservableCollection<SpellIssue> Issues { get; } = [];

    /// <summary>Слово, для которого показаны подсказки.</summary>
    [ObservableProperty]
    private SpellIssue? _selectedIssue;

    /// <summary>Есть ли опечатки в тексте.</summary>
    public bool HasIssues => Issues.Count > 0;

    /// <summary>Выбрано ли слово с опечаткой: показываем подсказки.</summary>
    public bool HasSelection => SelectedIssue is not null;

    /// <summary>Словарь загружен: проверка работает офлайн.</summary>
    public bool IsReady => _checker.IsAvailable;

    /// <summary>Статус проверки для интерфейса.</summary>
    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>Изменился выбранный опечатанный слово.</summary>
    partial void OnSelectedIssueChanged(SpellIssue? value) => OnPropertyChanged(nameof(HasSelection));

    /// <summary>Проверяет текст с задержкой ввода; предыдущая проверка отменяется.</summary>
    public async Task ScheduleAsync(string text)
    {
        _pending?.Cancel();
        _pending?.Dispose();
        _pending = new CancellationTokenSource();
        var token = _pending.Token;

        try
        {
            await Task.Delay(DebounceMilliseconds, token).ConfigureAwait(true);
            var issues = await _checker.CheckAsync(text, token).ConfigureAwait(true);

            Issues.Clear();
            foreach (var issue in issues)
            {
                Issues.Add(issue);
            }

            OnPropertyChanged(nameof(HasIssues));
            StatusText = issues.Count == 0
                ? "Ошибок нет"
                : $"Ошибок: {issues.Count}";
        }
        catch (OperationCanceledException)
        {
            // Ввод продолжается: проверка предыдущего текста больше не нужна.
        }
    }

    /// <summary>Заменяет слово на вариант из подсказки.</summary>
    public static string Replace(string text, SpellIssue issue, string replacement)
        => text[..issue.Start] + replacement + text[issue.End..];

    /// <summary>
    /// Добавляет слово в пользовательский словарь: оно больше не считается опечаткой
    /// и сохраняется локально (P1, AC-12).
    /// </summary>
    public async Task<bool> AddToDictionaryAsync(SpellIssue? issue)
    {
        if (issue is null || _userWords is null)
        {
            return false;
        }

        if (!await _userWords.AddAsync(issue.Word).ConfigureAwait(true))
        {
            return false;
        }

        Issues.Remove(issue);
        OnPropertyChanged(nameof(HasIssues));

        StatusText = Issues.Count == 0
            ? "Ошибок нет"
            : $"Ошибок: {Issues.Count}";

        if (SelectedIssue == issue)
        {
            SelectedIssue = null;
        }

        return true;
    }
}
