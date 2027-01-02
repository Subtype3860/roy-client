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

    private string _affPath;
    private string _dicPath;
    private readonly string _extractDirectory;
    private readonly IUserSpellDictionary? _userWords;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private WordList? _list;

    /// <summary>
    /// Словарь рядом с программой. Если файлов нет (телефон: файлы пакета
    /// недоступны как обычные файлы), словарь распаковывается из ресурсов сборки.
    /// </summary>
    /// <param name="dictionaryDirectory">Каталог со словарём; пусто — только ресурсы сборки.</param>
    /// <param name="extractDirectory">Каталог для распаковки словаря; пусто — системный временный.</param>
    public HunspellSpellChecker(
        string? dictionaryDirectory = null,
        string? extractDirectory = null,
        IUserSpellDictionary? userWords = null)
    {
        _affPath = string.IsNullOrEmpty(dictionaryDirectory)
            ? string.Empty
            : Path.Combine(dictionaryDirectory, "ru_RU.aff");
        _dicPath = string.IsNullOrEmpty(dictionaryDirectory)
            ? string.Empty
            : Path.Combine(dictionaryDirectory, "ru_RU.dic");
        _extractDirectory = string.IsNullOrEmpty(extractDirectory)
            ? Path.Combine(Path.GetTempPath(), "roy-spelling")
            : extractDirectory;
        _userWords = userWords;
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
                // Файла рядом с программой нет: словарь берётся из ресурсов сборки.
                if (!TryExtractEmbedded())
                {
                    return;
                }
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

        var words = SpellTokenizer.Extract(text);

        // Записи пользовательского словаря читаются до замка: хранилище — ввод-вывод.
        IReadOnlyList<string> userWords = [];

        if (_userWords is not null)
        {
            userWords = await _userWords.ListAsync(cancellationToken).ConfigureAwait(false);
        }

        // Составные записи («из-за», «ТОО Ромашка») отменяют проверку всех слов,
        // что в них попали: токенизатор такие слова разрезает (P1, §7.2, AC-12).
        var suppressed = UserWordMatcher.Suppressed(text, words, userWords);

        var issues = new List<SpellIssue>();

        // Словарь Hunspell небезопасен для параллельной работы: проверка идёт
        // под замком, иначе движок падает при одновременных проверках.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var index = 0; index < words.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var word = words[index];

                // Слово из пользовательского словаря опечаткой не считается (P1, AC-12).
                if (suppressed.Contains(index) || _userWords?.Contains(word.Word) == true)
                {
                    continue;
                }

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

    /// <summary>
    /// Распаковывает словарь из ресурсов сборки: на телефоне файлы приложения
    /// лежат внутри пакета и недоступны как обычные файлы (§4.3, SP-01).
    /// </summary>
    private bool TryExtractEmbedded()
    {
        try
        {
            Directory.CreateDirectory(_extractDirectory);

            var aff = Path.Combine(_extractDirectory, "ru_RU.aff");
            var dic = Path.Combine(_extractDirectory, "ru_RU.dic");

            ExtractEmbedded("ru_RU.aff", aff);
            ExtractEmbedded("ru_RU.dic", dic);

            _affPath = aff;
            _dicPath = dic;
            return true;
        }
        catch (Exception)
        {
            // Без словаря проверка просто не работает: интерфейс это показывает.
            return false;
        }
    }

    /// <summary>Достаёт файл словаря из ресурсов сборки.</summary>
    private static void ExtractEmbedded(string fileName, string targetPath)
    {
        var assembly = typeof(HunspellSpellChecker).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith("." + fileName, StringComparison.Ordinal));

        if (resourceName is null)
        {
            throw new InvalidOperationException("Словарь " + fileName + " не найден в ресурсах сборки.");
        }

        using var source = assembly.GetManifestResourceStream(resourceName);
        if (source is null)
        {
            throw new InvalidOperationException("Словарь " + fileName + " не читается из ресурсов сборки.");
        }

        using var target = File.Create(targetPath);
        source.CopyTo(target);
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
