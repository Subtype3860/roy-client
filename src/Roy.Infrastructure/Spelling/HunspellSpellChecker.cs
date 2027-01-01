using WeCantSpell.Hunspell;
using Roy.Application.Abstractions;
using Roy.Core.Spelling;

namespace Roy.Infrastructure.Spelling;

/// <summary>
/// Проверка орфографии по словарю Hunspell ru_RU (§6.11, SP-01, AC-12).
/// Движок управляемый: проверка работает офлайн на всех целевых ОС,
/// текст никуда не отправляется.
/// </summary>
public sealed class HunspellSpellChecker : ISpellChecker
{
    /// <summary>Максимум подсказок на одно слово.</summary>
    public const int MaxSuggestions = 5;

    private readonly string _affPath;
    private readonly string _dicPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private WordList? _list;

    public HunspellSpellChecker(string dictionaryDirectory)
    {
        _affPath = Path.Combine(dictionaryDirectory, "ru_RU.aff");
        _dicPath = Path.Combine(dictionaryDirectory, "ru_RU.dic");
    }

    /// <summary>Словарь загружен и проверка доступна.</summary>
    public bool IsAvailable => _list is not null;

    /// <summary>Загружает словарь, если он ещё не загружен.</summary>
    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_list is not null)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_list is not null)
            {
                return;
            }

            if (!File.Exists(_affPath) || !File.Exists(_dicPath))
            {
                return;
            }

            // Словарь большой: грузим в фоне, чтобы не блокировать интерфейс.
            _list = await Task
                .Run(() => WordList.CreateFromFiles(_dicPath, _affPath), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SpellIssue>> CheckAsync(string text, CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        var list = _list;
        if (list is null)
        {
            return [];
        }

        var issues = new List<SpellIssue>();

        // Словарь Hunspell небезопасен для параллельной работы: проверка идёт
        // под замком, иначе движок падает при одновременных проверках.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var word in SpellTokenizer.Extract(text))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (list.Check(word.Word))
                {
                    continue;
                }

                var suggestions = list.Suggest(word.Word).Take(MaxSuggestions).ToList();
                issues.Add(new SpellIssue(word.Word, word.Start, word.Length, suggestions));
            }
        }
        finally
        {
            _gate.Release();
        }

        return issues;
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(string word, CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        var list = _list;
        if (list is null || string.IsNullOrWhiteSpace(word))
        {
            return [];
        }

        // Подсказки тоже читают словарь: без замка параллельный вызов ломает движок.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return list.Suggest(word).Take(MaxSuggestions).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }
}
