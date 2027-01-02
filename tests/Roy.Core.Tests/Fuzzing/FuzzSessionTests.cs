using Roy.Fuzzing;

namespace Roy.Core.Tests.Fuzzing;

/// <summary>
/// Стенд долгого прогона (AC-13): сессия обязана ловить падение разбора,
/// сохранять вход и позволять пройти его заново.
/// </summary>
public sealed class FuzzSessionTests
{
    [Fact]
    public void У_каждой_цели_есть_образцы_корпуса()
    {
        foreach (var target in FuzzTargets.All)
        {
            var seeds = FuzzCorpus.Seeds().Where(seed => seed.Parser == target.Name).ToList();
            Assert.True(seeds.Count > 0, "У цели " + target.Name + " нет образцов корпуса.");
        }
    }

    [Fact]
    public void Сессия_ловит_падение_и_сохраняет_вход()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "fuzz-artifacts");
        var broken = new FuzzTarget(
            FuzzCorpus.ParserCbor,
            _ => throw new InvalidOperationException("падение разбора"));

        try
        {
            var reports = FuzzSession.Run(
                new FuzzSessionOptions
                {
                    TargetOverrides = [broken],
                    IterationsPerTarget = 3,
                    ArtifactsDirectory = directory,
                },
                cancellationToken: TestContext.Current.CancellationToken);

            var report = reports.Single();
            Assert.NotEmpty(report.Findings);

            var finding = report.Findings[0];
            Assert.Equal("InvalidOperationException", finding.Kind);

            var artifact = Path.Combine(directory, finding.Target + "-" + finding.Iteration + ".bin");
            Assert.True(File.Exists(artifact), "Файл входа не сохранён: " + artifact);
            Assert.Equal(finding.Input, File.ReadAllBytes(artifact));

            // Повтор сохранённого входа даёт ту же находку: прогон воспроизводим.
            var again = Assert.Throws<InvalidOperationException>(() => broken.Run(File.ReadAllBytes(artifact)));
            Assert.Equal("падение разбора", again.Message);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void Одиночная_медленная_итерация_не_считается_зависанием()
    {
        var count = 0;
        var target = new FuzzTarget(FuzzCorpus.ParserCbor, _ =>
        {
            count++;

            if (count == 1)
            {
                Thread.Sleep(200);
            }

            return false;
        });

        var reports = FuzzSession.Run(
            new FuzzSessionOptions
            {
                TargetOverrides = [target],
                IterationsPerTarget = 5,
                MaxIterationTime = TimeSpan.FromMilliseconds(50),
            },
            cancellationToken: TestContext.Current.CancellationToken);

        var report = reports.Single();
        Assert.Empty(report.Findings);
        Assert.Equal(5, report.Iterations);
    }

    [Fact]
    public void Долгие_итерации_подряд_считаются_зависанием()
    {
        var target = new FuzzTarget(FuzzCorpus.ParserCbor, _ =>
        {
            Thread.Sleep(120);
            return false;
        });

        var reports = FuzzSession.Run(
            new FuzzSessionOptions
            {
                TargetOverrides = [target],
                IterationsPerTarget = 10,
                MaxIterationTime = TimeSpan.FromMilliseconds(50),
            },
            cancellationToken: TestContext.Current.CancellationToken);

        var report = reports.Single();
        var finding = Assert.Single(report.Findings);
        Assert.Equal("Зависание", finding.Kind);
    }

    [Fact]
    public void Прогон_по_всем_целям_даёт_отчёт_по_каждой()
    {
        var reports = FuzzSession.Run(
            new FuzzSessionOptions
            {
                IterationsPerTarget = 50,
                TimeBudget = TimeSpan.FromMinutes(1),
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(FuzzTargets.All.Count, reports.Count);

        foreach (var report in reports)
        {
            Assert.Equal(50, report.Iterations);
            Assert.Empty(report.Findings);
        }
    }
}
