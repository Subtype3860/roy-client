using Roy.Core.Spelling;
using Roy.Infrastructure.Spelling;

namespace Roy.Core.Tests;

/// <summary>
/// Проверка орфографии русского языка офлайн (§6.11, SP-01, AC-12):
/// словарь Hunspell ru_RU, поиск опечаток и подсказки.
/// </summary>
public sealed class SpellCheckTests
{
    private static HunspellSpellChecker CreateChecker()
        => new(Path.Combine(AppContext.BaseDirectory, "Spelling"));

    [Fact]
    public async Task Словарь_загружается_и_правильное_слово_не_отмечается()
    {
        var ct = TestContext.Current.CancellationToken;
        var checker = CreateChecker();

        await checker.EnsureLoadedAsync(ct);
        Assert.True(checker.IsAvailable, "Словарь Hunspell не загрузился.");

        var issues = await checker.CheckAsync("Это правильное предложение на русском языке.", ct);
        Assert.Empty(issues);
    }

    [Fact]
    public async Task Опечатка_находится_и_даётся_подсказка()
    {
        var ct = TestContext.Current.CancellationToken;
        var checker = CreateChecker();

        var issues = await checker.CheckAsync("Во дворе провалился асфальт, машыны объезжают.", ct);

        var issue = Assert.Single(issues);
        Assert.Equal("машыны", issue.Word);
        Assert.Equal(29, issue.Start);
        Assert.True(issue.HasSuggestions);
        Assert.Contains("машины", issue.Suggestions);
    }

    [Fact]
    public async Task Подсказки_для_слова_возвращаются_отдельно()
    {
        var ct = TestContext.Current.CancellationToken;
        var checker = CreateChecker();

        var suggestions = await checker.SuggestAsync("машыны", ct);
        Assert.NotEmpty(suggestions);
    }

    [Fact]
    public void Токенизатор_выделяет_слова_с_позициями()
    {
        var text = "Привет, мир!";
        var words = SpellTokenizer.Extract(text);

        Assert.Equal(2, words.Count);
        Assert.Equal("Привет", words[0].Word);
        Assert.Equal(0, words[0].Start);
        Assert.Equal("мир", words[1].Word);
        Assert.Equal(8, words[1].Start);
    }

    [Fact]
    public void Ссылки_почта_и_код_не_проверяются()
    {
        var text = "Пиши на user@example.com или на https://example.com/path, код = 12345";
        var words = SpellTokenizer.Extract(text);

        Assert.DoesNotContain(words, word => word.Word == "example");
        Assert.DoesNotContain(words, word => word.Word == "com");
        Assert.DoesNotContain(words, word => word.Word == "user");
        Assert.DoesNotContain(words, word => word.Word == "path");
    }

    [Fact]
    public void Составные_слова_разбиваются_по_дефису()
    {
        var words = SpellTokenizer.Extract("из-за моря");

        Assert.Equal(3, words.Count);
        Assert.Equal("из", words[0].Word);
        Assert.Equal("за", words[1].Word);
        Assert.Equal("моря", words[2].Word);
    }

    [Fact]
    public void Короткие_слова_не_проверяются()
    {
        var words = SpellTokenizer.Extract("я и в");

        Assert.Empty(words);
    }
}
