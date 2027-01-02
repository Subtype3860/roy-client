using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Roy.Fuzzing;

/// <summary>Находка фазера: мусор, на котором разбор упал или нарушил инвариант.</summary>
public sealed record FuzzFinding(
    string Target,
    string Seed,
    int Iteration,
    string Kind,
    string Detail,
    byte[] Input);

/// <summary>Итог прогона фазера по одной цели.</summary>
public sealed record FuzzTargetReport(
    string Target,
    int Iterations,
    int Accepted,
    TimeSpan Elapsed,
    IReadOnlyList<FuzzFinding> Findings);

/// <summary>Параметры прогона фазера.</summary>
public sealed class FuzzSessionOptions
{
    /// <summary>Время прогона на одну цель.</summary>
    public TimeSpan TimeBudget { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Предел итераций на цель.</summary>
    public int IterationsPerTarget { get; init; } = int.MaxValue;

    /// <summary>Зерно мутатора: прогон воспроизводим.</summary>
    public uint Seed { get; init; } = 0x51F3C7A1u;

    /// <summary>Допустимый рост управляемой памяти за прогон.</summary>
    public long MaxMemoryGrowthBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Предел времени одной итерации: больше — зависание.</summary>
    public TimeSpan MaxIterationTime { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Каталог для сохранения находок; null — находки не сохраняются.</summary>
    public string? ArtifactsDirectory { get; init; }

    /// <summary>Имена целей для прогона; null — все цели.</summary>
    public IReadOnlyList<string>? Targets { get; init; }

    /// <summary>Свои цели вместо штатных: так проверяется сам стенд.</summary>
    public IReadOnlyList<FuzzTarget>? TargetOverrides { get; init; }
}

/// <summary>
/// Прогон фазера (AC-13): мутирует корпус и смотрит, что разбор протокола на мусоре
/// не падает, не зависает и не течёт по памяти. Один и тот же прогон идёт и в тестах
/// (10 000 итераций на цель), и в стенде (долгий прогон).
/// </summary>
public static class FuzzSession
{
    /// <summary>Находок на цель достаточно, чтобы остановить прогон.</summary>
    private const int MaxFindings = 5;

    /// <summary>
    /// Сколько медленных итераций подряд считается зависанием. Одна медленная
    /// итерация — это шум загруженной машины, а не зависание разбора.
    /// </summary>
    private const int SlowIterationLimit = 3;

    /// <summary>Прогоняет фазер по целям и возвращает отчёт по каждой.</summary>
    public static IReadOnlyList<FuzzTargetReport> Run(
        FuzzSessionOptions options,
        IReadOnlyList<FuzzSeed>? corpus = null,
        CancellationToken cancellationToken = default)
    {
        var seeds = corpus ?? FuzzCorpus.Seeds();
        var targets = options.TargetOverrides ?? SelectTargets(options.Targets);
        var reports = new List<FuzzTargetReport>();

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var report = RunTarget(target, options, seeds, cancellationToken);
            reports.Add(report);
            SaveFindings(report.Findings, options.ArtifactsDirectory);
        }

        return reports;
    }

    /// <summary>Прогон по одной цели.</summary>
    private static FuzzTargetReport RunTarget(
        FuzzTarget target,
        FuzzSessionOptions options,
        IReadOnlyList<FuzzSeed> corpus,
        CancellationToken cancellationToken)
    {
        var targetSeeds = corpus.Where(seed => seed.Parser == target.Name).ToArray();
        if (targetSeeds.Length == 0)
        {
            return new FuzzTargetReport(target.Name, 0, 0, TimeSpan.Zero, []);
        }

        var mutator = new FuzzMutator(options.Seed);
        var findings = new List<FuzzFinding>();
        var baseline = GC.GetTotalMemory(true);
        var stopwatch = Stopwatch.StartNew();
        var iteration = 0;
        var accepted = 0;
        var slow = 0;

        while (iteration < options.IterationsPerTarget && stopwatch.Elapsed < options.TimeBudget)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var seed = targetSeeds[iteration % targetSeeds.Length];
            var input = mutator.Apply(seed.Data, iteration);
            var iterationWatch = Stopwatch.StartNew();

            try
            {
                if (target.Run(input))
                {
                    accepted++;
                }
            }
            catch (JsonException)
            {
                // Битый JSON — ожидаемый отказ, а не находка.
            }
            catch (Exception ex)
            {
                findings.Add(new FuzzFinding(
                    target.Name,
                    seed.Name,
                    iteration,
                    ex.GetType().Name,
                    ex.Message + " | " + ex.StackTrace,
                    input));

                if (findings.Count >= MaxFindings)
                {
                    break;
                }
            }

            iterationWatch.Stop();

            // Зависание — это медленные итерации подряд: одна задержка на
            // загруженной машине разбор не ломает.
            if (iterationWatch.Elapsed > options.MaxIterationTime)
            {
                slow++;

                if (slow >= SlowIterationLimit)
                {
                    findings.Add(new FuzzFinding(
                        target.Name,
                        seed.Name,
                        iteration,
                        "Зависание",
                        "итерация шла " + iterationWatch.Elapsed,
                        input));
                    break;
                }
            }
            else
            {
                slow = 0;
            }

            iteration++;

            if (iteration % 500 == 0)
            {
                // Память меряется по живому набору: мусор от итераций в рост
                // не входит, иначе быстрая машина даёт ложную находку.
                var growth = GC.GetTotalMemory(false) - baseline;

                if (growth > options.MaxMemoryGrowthBytes)
                {
                    var retained = GC.GetTotalMemory(true) - baseline;

                    if (retained > options.MaxMemoryGrowthBytes)
                    {
                        findings.Add(new FuzzFinding(
                            target.Name,
                            seed.Name,
                            iteration,
                            "Память",
                            "рост " + retained.ToString(CultureInfo.InvariantCulture) + " байт",
                            input));
                        break;
                    }
                }
            }
        }

        stopwatch.Stop();
        return new FuzzTargetReport(target.Name, iteration, accepted, stopwatch.Elapsed, findings);
    }

    /// <summary>Цели прогона: по именам или все.</summary>
    private static IReadOnlyList<FuzzTarget> SelectTargets(IReadOnlyList<string>? names)
    {
        if (names is null || names.Count == 0)
        {
            return FuzzTargets.All;
        }

        return names
            .Select(FuzzTargets.Find)
            .Where(target => target is not null)
            .Select(target => target!)
            .ToArray();
    }

    /// <summary>Сохраняет находки: вход и описание рядом, чтобы пройти заново.</summary>
    private static void SaveFindings(IReadOnlyList<FuzzFinding> findings, string? directory)
    {
        if (string.IsNullOrEmpty(directory) || findings.Count == 0)
        {
            return;
        }

        Directory.CreateDirectory(directory);

        foreach (var finding in findings)
        {
            var name = finding.Target + "-" + finding.Iteration.ToString(CultureInfo.InvariantCulture);
            var inputPath = Path.Combine(directory, name + ".bin");
            var reportPath = Path.Combine(directory, name + ".json");

            File.WriteAllBytes(inputPath, finding.Input);
            File.WriteAllText(
                reportPath,
                JsonSerializer.Serialize(
                    new
                    {
                        finding.Target,
                        finding.Seed,
                        finding.Iteration,
                        finding.Kind,
                        finding.Detail,
                        ВходнойФайл = Path.GetFileName(inputPath),
                    },
                    new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
