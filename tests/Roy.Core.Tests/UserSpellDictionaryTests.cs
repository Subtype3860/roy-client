using Roy.Application.UseCases;
using Roy.Infrastructure.Spelling;
using Roy.Infrastructure.Storage;

namespace Roy.Core.Tests;

/// <summary>
/// Пользовательский словарь (P1, §7.2, AC-12): имена, термины и редкие слова
/// не считаются опечатками, слова переживают перезапуск и ничего не уходят в сеть.
/// </summary>
public sealed class UserSpellDictionaryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "test-data",
        "spelldict-" + Guid.NewGuid().ToString("N"));

    private readonly LiteDbLocalStore _store;

    public UserSpellDictionaryTests()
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
    public async Task Слово_из_словаря_не_отмечается_как_опечатка()
    {
        var ct = TestContext.Current.CancellationToken;
        var dictionary = new UserSpellDictionary(_store);

        var plain = CreateChecker();
        var withWords = CreateChecker(dictionary);

        var before = await plain.CheckAsync("В слове ыыы опечатка", ct);
        Assert.Contains(before, issue => issue.Word == "ыыы");

        await dictionary.AddAsync("ыыы", ct);

        var after = await withWords.CheckAsync("В слове ыыы опечатка", ct);
        Assert.DoesNotContain(after, issue => issue.Word == "ыыы");
    }

    [Fact]
    public async Task Словарь_переживает_перезапуск_приложения()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new UserSpellDictionary(_store);
        await first.AddAsync("роишник", ct);

        // Новый запуск приложения: словарь читается из хранилища заново.
        var second = new UserSpellDictionary(_store);
        var words = await second.ListAsync(ct);

        Assert.Contains("роишник", words);
        Assert.True(second.Contains("РОИШНИК"));
    }

    [Fact]
    public async Task Повторное_добавление_слова_ничего_не_меняет()
    {
        var ct = TestContext.Current.CancellationToken;
        var dictionary = new UserSpellDictionary(_store);

        Assert.True(await dictionary.AddAsync("роишник", ct));
        Assert.False(await dictionary.AddAsync("роишник", ct));

        var words = await dictionary.ListAsync(ct);
        Assert.Single(words);
    }

    [Fact]
    public async Task Удалённое_слово_снова_проверяется_по_общему_словарю()
    {
        var ct = TestContext.Current.CancellationToken;
        var dictionary = new UserSpellDictionary(_store);
        var checker = CreateChecker(dictionary);

        await dictionary.AddAsync("ыыы", ct);
        Assert.DoesNotContain(await checker.CheckAsync("Слово ыыы тут", ct), issue => issue.Word == "ыыы");

        Assert.True(await dictionary.RemoveAsync("ыыы", ct));

        Assert.Contains(await checker.CheckAsync("Слово ыыы тут", ct), issue => issue.Word == "ыыы");
    }

    [Fact]
    public async Task Пустое_слово_в_словарь_не_попадает()
    {
        var ct = TestContext.Current.CancellationToken;
        var dictionary = new UserSpellDictionary(_store);

        Assert.False(await dictionary.AddAsync("   ", ct));
        Assert.Empty(await dictionary.ListAsync(ct));
    }

    /// <summary>Проверка орфографии: обычная или с пользовательским словарём.</summary>
    private HunspellSpellChecker CreateChecker(UserSpellDictionary? dictionary = null)
        => new(
            Path.Combine(AppContext.BaseDirectory, "Spelling"),
            Path.Combine(_root, "spelling"),
            dictionary);
}
