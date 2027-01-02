using Roy.Fuzzing;

namespace Roy.Core.Tests.Fuzzing;

/// <summary>
/// Фаззинг парсеров (AC-13, R15): для каждого парсера не меньше 10 000 итераций.
/// Находка — любое непредвиденное исключение, нарушение инварианта или рост
/// памяти: парсер обязан отклонять мусор, а не падать. Прогон идёт тем же
/// кодом, что и стенд долгого прогона.
/// </summary>
public sealed class ParserFuzzTests
{
    /// <summary>Число итераций на парсер (AC-13: не меньше 10 000).</summary>
    private const int Iterations = 10_000;

    [Fact]
    public void Фазер_на_разбор_CBOR()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserCbor));
    }

    [Fact]
    public void Фазер_на_разбор_контейнера_WebM()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserWebm));
    }

    [Fact]
    public void Фазер_на_разбор_контейнера_WebP()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserWebp));
    }

    [Fact]
    public void Фазер_на_разбор_JSON()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserJson));
    }

    [Fact]
    public void Фазер_на_разбор_ссылок_и_параметров()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserText));
    }

    [Fact]
    public async Task Корпус_в_репозитории_совпадает_с_кодом()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Path.Combine(AppContext.BaseDirectory, FuzzCorpus.DirectoryName);
        var rewrite = Environment.GetEnvironmentVariable("ROY_FUZZ_WRITE") == "1";

        if (rewrite)
        {
            Directory.CreateDirectory(folder);
        }

        foreach (var seed in FuzzCorpus.Seeds())
        {
            var path = Path.Combine(folder, seed.Name + ".b64");
            var expected = Convert.ToBase64String(seed.Data);

            if (rewrite)
            {
                // Пересборка корпуса: файл обновляется тем, что собирает код.
                await File.WriteAllTextAsync(path, expected, ct);
            }

            Assert.True(File.Exists(path), "Файл корпуса отсутствует: " + path);
            var actual = (await File.ReadAllTextAsync(path, ct)).Trim();
            Assert.True(expected == actual, "Файл корпуса разошёлся с кодом: " + seed.Name);
        }
    }

    /// <summary>Прогон фазера по одной цели.</summary>
    private static FuzzTargetReport Run(string parser)
    {
        var reports = FuzzSession.Run(new FuzzSessionOptions
        {
            Targets = [parser],
            IterationsPerTarget = Iterations,
            TimeBudget = TimeSpan.FromMinutes(2),
        });

        return reports.Single();
    }

    /// <summary>Находок быть не должно, а прогон — уложиться в разумное время.</summary>
    private static void AssertNoFindings(FuzzTargetReport report)
    {
        if (report.Findings.Count > 0)
        {
            var first = report.Findings[0];
            Assert.Fail(
                "Фазер нашёл находок: " + report.Findings.Count
                + "; первая: " + first.Seed + ", итерация " + first.Iteration
                + ", " + first.Kind + ": " + first.Detail);
        }

        Assert.True(report.Elapsed < TimeSpan.FromMinutes(2), "Фазер шёл слишком долго: " + report.Elapsed);
    }
}
