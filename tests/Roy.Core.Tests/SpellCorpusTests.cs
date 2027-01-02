using System.Diagnostics;
using System.Text.Json;
using Roy.Application.Abstractions;
using Roy.Application.UseCases;
using Roy.Core.Spelling;
using Roy.Infrastructure.Spelling;
using Roy.Ui.ViewModels;
using Roy.Infrastructure.Storage;

namespace Roy.Core.Tests;

/// <summary>
/// Корпус живой русской орфографии (AC-12): тысяча слов из общего словаря не
/// должна давать ложных срабатываний, опечатки должны находиться, а технические
/// термины и записи пользовательского словаря — не считаться опечатками.
/// </summary>
public sealed class SpellCorpusTests : IDisposable
{
    /// <summary>Бюджет §10.1: проверка не дороже 150 мс на слово.</summary>
    private const double BudgetPerWordMs = 150;

    /// <summary>Размер корпуса из общего словаря (§10.1: список из 1000 слов).</summary>
    private const int CorpusSize = 1000;

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "spellcorpus-" + Guid.NewGuid().ToString("N"));

    private readonly LiteDbLocalStore _store;

    public SpellCorpusTests()
    {
        Directory.CreateDirectory(_root);
        _store = new LiteDbLocalStore(Path.Combine(_root, "roy.db"));
    }

    public void Dispose()
    {
        _store.Dispose();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Тысяча_живых_слов_не_дают_ложных_срабатываний()
    {
        var ct = TestContext.Current.CancellationToken;
        var checker = CreateChecker();

        await checker.EnsureLoadedAsync(ct);
        Assert.True(checker.IsAvailable, "Словарь Hunspell не загрузился.");

        var words = SampleWords(CorpusSize);
        Assert.Equal(CorpusSize, words.Count);

        var text = string.Join(' ', words);
        var watch = Stopwatch.StartNew();
        var issues = await checker.CheckAsync(text, ct);
        watch.Stop();

        if (issues.Count > 0)
        {
            Assert.Fail(
                "Ложные срабатывания на живых словах: "
                + string.Join(", ", issues.Select(issue => issue.Word).Distinct().Take(20)));
        }

        var perWord = watch.Elapsed.TotalMilliseconds / words.Count;
        Assert.True(
            perWord <= BudgetPerWordMs,
            $"Проверка стоит {perWord:F2} мс на слово при бюджете {BudgetPerWordMs} мс.");
    }

    [Fact]
    public async Task Опечатки_корпуса_находятся_и_исправляются()
    {
        var ct = TestContext.Current.CancellationToken;
        var checker = CreateChecker();
        var vector = LoadVector();

        var missed = new List<string>();
        var withoutSuggestions = new List<string>();

        foreach (var pair in vector.Typos)
        {
            var issues = await checker.CheckAsync("Текст: " + pair.Typo + ".", ct);
            var issue = issues.FirstOrDefault(item => item.Word == pair.Typo);

            if (issue is null)
            {
                missed.Add(pair.Typo);
                continue;
            }

            if (!issue.HasSuggestions)
            {
                withoutSuggestions.Add(pair.Typo);
            }
        }

        if (missed.Count > 0)
        {
            Assert.Fail("Опечатки не найдены: " + string.Join(", ", missed));
        }

        if (withoutSuggestions.Count > 0)
        {
            Assert.Fail("Опечатки без подсказок: " + string.Join(", ", withoutSuggestions));
        }
    }

    [Fact]
    public async Task Технические_термины_не_считаются_опечатками()
    {
        var ct = TestContext.Current.CancellationToken;
        var checker = CreateChecker();
        var vector = LoadVector();

        var issues = await checker.CheckAsync(string.Join(' ', vector.Terms), ct);

        if (issues.Count > 0)
        {
            Assert.Fail("Термины помечены опечатками: " + string.Join(", ", issues.Select(issue => issue.Word)));
        }
    }

    [Fact]
    public async Task Составные_записи_словаря_отменяют_проверку_слов()
    {
        var ct = TestContext.Current.CancellationToken;
        var dictionary = new UserSpellDictionary(_store);
        var checker = CreateChecker(dictionary);
        var vector = LoadVector();

        foreach (var entry in vector.UserWords)
        {
            await dictionary.AddAsync(entry.Entry, ct);
        }

        foreach (var entry in vector.UserWords)
        {
            var issues = await checker.CheckAsync(entry.Text, ct);

            if (issues.Count > 0)
            {
                Assert.Fail(
                    $"Запись «{entry.Entry}» не отменила проверку: "
                    + string.Join(", ", issues.Select(issue => issue.Word)));
            }
        }
    }

    [Fact]
    public async Task Замена_исправляет_слово_в_тексте()
    {
        var ct = TestContext.Current.CancellationToken;
        var checker = CreateChecker();

        var text = "Во дворе провалился асфальт, машыны объезжают.";
        var issues = await checker.CheckAsync(text, ct);
        var issue = Assert.Single(issues);

        var fixedText = SpellCheckSession.Replace(text, issue, "машины");

        Assert.Contains("машины объезжают", fixedText);
        Assert.DoesNotContain("машыны", fixedText);

        // После замены в тексте не осталось опечаток.
        var after = await checker.CheckAsync(fixedText, ct);
        Assert.Empty(after);
    }

    /// <summary>Проверка со словарём пользователя.</summary>
    private static HunspellSpellChecker CreateChecker(IUserSpellDictionary? dictionary = null)
        => new(Path.Combine(AppContext.BaseDirectory, "Spelling"), null, dictionary);

    /// <summary>Корпус из файла: опечатки, термины и записи словаря.</summary>
    private static CorpusVector LoadVector()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestVectors", "spelling-ru.json");
        var json = File.ReadAllText(path);

        return JsonSerializer.Deserialize<CorpusVector>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Корпус орфографии не прочитан: " + path);
    }

    /// <summary>
    /// Живые слова из общего словаря: берутся равномерно из файла ru_RU.dic,
    /// чтобы корпус был большим и повторяемым.
    /// </summary>
    private static IReadOnlyList<string> SampleWords(int count)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Spelling", "ru_RU.dic");
        var valid = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in File.ReadLines(path))
        {
            var trimmed = line.Trim();

            if (IsPlainWord(trimmed) && seen.Add(trimmed))
            {
                valid.Add(trimmed);
            }
        }

        // Шаг по списку равномерный: корпус не должен собираться из начала файла.
        var step = Math.Max(1, valid.Count / count);
        var words = new List<string>(count);

        for (var index = 0; index < valid.Count && words.Count < count; index += step)
        {
            words.Add(valid[index]);
        }

        return words;
    }

    /// <summary>Обычное слово: без флагов, запретов и не-русских букв.</summary>
    private static bool IsPlainWord(string line)
    {
        if (line.Length < 6 || line.Contains('/') || line.Contains('!') || line.Contains('*'))
        {
            return false;
        }

        var vowels = 0;

        foreach (var ch in line)
        {
            if (ch is < 'а' or > 'я')
            {
                return false;
            }

            if (ch is 'а' or 'е' or 'ё' or 'и' or 'о' or 'у' or 'ы' or 'э' or 'ю' or 'я')
            {
                vowels++;
            }
        }

        return vowels >= 3;
    }

    /// <summary>Корпус орфографии из файла.</summary>
    private sealed record CorpusVector(
        IReadOnlyList<TypoPair> Typos,
        IReadOnlyList<string> Terms,
        IReadOnlyList<UserEntry> UserWords);

    /// <summary>Слово и его опечатка.</summary>
    private sealed record TypoPair(string Word, string Typo);

    /// <summary>Запись пользовательского словаря и текст с ней.</summary>
    private sealed record UserEntry(string Entry, string Text);
}
