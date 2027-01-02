using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Roy.Fuzzing;

namespace Roy.Fuzz;

/// <summary>
/// Фазер-стенд (AC-13): долгий прогон по парсерам протокола.
///
/// Запуск:
///   dotnet run --project src/Roy.Fuzz -- --fuzz --seconds=600 --artifacts=docs/artifacts/fuzz
///
/// Прогон детерминированный: зерно мутатора и номер итерации задают вход, поэтому
/// находку можно повторить через --replay=файл.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        CommandLine command;

        try
        {
            command = CommandLine.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(CommandLine.Usage);
            return 1;
        }

        if (command.ShowHelp)
        {
            Console.WriteLine(CommandLine.Usage);
            return 0;
        }

        if (command.ListTargets)
        {
            foreach (var target in FuzzTargets.All)
            {
                Console.WriteLine(target.Name);
            }

            return 0;
        }

        if (command.ReplayPath is not null)
        {
            return Replay(command.ReplayPath);
        }

        return Run(command);
    }

    /// <summary>Долгий прогон фазера по целям.</summary>
    private static int Run(CommandLine command)
    {
        var options = new FuzzSessionOptions
        {
            TimeBudget = TimeSpan.FromSeconds(command.Seconds),
            IterationsPerTarget = command.Iterations,
            Seed = command.Seed,
            MaxMemoryGrowthBytes = command.MaxMemoryMegabytes * 1024L * 1024L,
            MaxIterationTime = TimeSpan.FromMilliseconds(command.MaxIterationMilliseconds),
            ArtifactsDirectory = command.ArtifactsDirectory,
            Targets = command.Targets.Count == 0 ? null : command.Targets,
        };

        var names = options.Targets is null
            ? string.Join(", ", FuzzTargets.All.Select(target => target.Name))
            : string.Join(", ", options.Targets);

        Console.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "Фазер-стенд: цели — {0}; время на цель — {1:F0} с; итераций на цель — {2}; зерно — 0x{3:X8}.",
            names,
            options.TimeBudget.TotalSeconds,
            options.IterationsPerTarget == int.MaxValue ? "без предела" : options.IterationsPerTarget.ToString(CultureInfo.InvariantCulture),
            options.Seed));

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        var stopwatch = Stopwatch.StartNew();
        IReadOnlyList<FuzzTargetReport> reports;

        try
        {
            reports = FuzzSession.Run(options, cancellationToken: cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Прогон остановлен.");
            return 3;
        }

        stopwatch.Stop();

        var findings = reports.SelectMany(report => report.Findings).ToList();

        foreach (var report in reports)
        {
            Console.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "  {0}: итераций {1}, принято {2}, время {3:F1} с, находок {4}.",
                report.Target,
                report.Iterations,
                report.Accepted,
                report.Elapsed.TotalSeconds,
                report.Findings.Count));
        }

        var summary = new
        {
            ok = findings.Count == 0,
            elapsedSeconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 1),
            targets = reports.Select(report => new
            {
                report.Target,
                report.Iterations,
                report.Accepted,
                elapsedSeconds = Math.Round(report.Elapsed.TotalSeconds, 1),
                findings = report.Findings.Count,
            }),
            findings = findings.Select(finding => new
            {
                finding.Target,
                finding.Seed,
                finding.Iteration,
                finding.Kind,
                finding.Detail,
            }),
        };

        Console.WriteLine(JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));

        if (findings.Count > 0)
        {
            Console.Error.WriteLine("Фазер нашёл находок: " + findings.Count);
            return 2;
        }

        Console.WriteLine("Находок нет.");
        return 0;
    }

    /// <summary>Повтор сохранённого входа: показывает, какая цель на нём падает.</summary>
    private static int Replay(string path)
    {
        if (!File.Exists(path))
        {
            Console.Error.WriteLine("Файл входа не найден: " + path);
            return 1;
        }

        var data = File.ReadAllBytes(path);
        Console.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "Повтор входа {0} ({1} байт):",
            path,
            data.Length));

        var failed = false;

        foreach (var target in FuzzTargets.All)
        {
            try
            {
                target.Run(data);
                Console.WriteLine("  " + target.Name + ": разбор без находки");
            }
            catch (Exception ex)
            {
                failed = true;
                Console.WriteLine("  " + target.Name + ": НАХОДКА " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        return failed ? 2 : 0;
    }
}

/// <summary>Команды стенда.</summary>
internal sealed class CommandLine
{
    /// <summary>Справка по командам.</summary>
    public const string Usage = """
        Фазер-стенд протокола «Роя» (AC-13).

          --fuzz                     долгий прогон по целям (по умолчанию)
          --seconds=N                время на цель, секунд (по умолчанию 60)
          --iterations=N             предел итераций на цель (по умолчанию без предела)
          --target=NAME              цель: cbor, webm, webp, json, text (можно повторять)
          --seed=HEX                 зерно мутатора (по умолчанию 0x51F3C7A1)
          --max-memory-mb=N          допустимый рост памяти, МБ (по умолчанию 64)
          --max-iteration-ms=N       предел времени одной итерации, мс (по умолчанию 5000)
          --artifacts=DIR            каталог для сохранения находок
          --replay=FILE              повторить сохранённый вход
          --list                     список целей
          --help                     эта справка

        Код возврата: 0 — находок нет, 2 — находки, 1 — ошибка команды, 3 — прервано.
        """;

    public bool ShowHelp { get; private set; }

    public bool ListTargets { get; private set; }

    public string? ReplayPath { get; private set; }

    public int Seconds { get; private set; } = 60;

    public int Iterations { get; private set; } = int.MaxValue;

    public uint Seed { get; private set; } = 0x51F3C7A1u;

    public int MaxMemoryMegabytes { get; private set; } = 64;

    public int MaxIterationMilliseconds { get; private set; } = 5000;

    public string? ArtifactsDirectory { get; private set; }

    public List<string> Targets { get; } = [];

    /// <summary>Разбирает команду.</summary>
    public static CommandLine Parse(string[] args)
    {
        var command = new CommandLine
        {
            ShowHelp = args.Contains("--help") || args.Contains("-h"),
            ListTargets = args.Contains("--list"),
        };

        foreach (var arg in args)
        {
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = arg[2..].Split('=', 2);
            var name = parts[0];
            var value = parts.Length > 1 ? parts[1] : null;

            switch (name)
            {
                case "fuzz":
                    break;

                case "seconds":
                    command.Seconds = ParseNumber(name, value);
                    break;

                case "iterations":
                    command.Iterations = ParseNumber(name, value);
                    break;

                case "target":
                    if (value is null)
                    {
                        throw new ArgumentException("Не указана цель: --target=NAME");
                    }

                    command.Targets.Add(value);
                    break;

                case "seed":
                    command.Seed = ParseSeed(value);
                    break;

                case "max-memory-mb":
                    command.MaxMemoryMegabytes = ParseNumber(name, value);
                    break;

                case "max-iteration-ms":
                    command.MaxIterationMilliseconds = ParseNumber(name, value);
                    break;

                case "artifacts":
                    command.ArtifactsDirectory = value ?? throw new ArgumentException("Не указан каталог: --artifacts=DIR");
                    break;

                case "replay":
                    command.ReplayPath = value ?? throw new ArgumentException("Не указан файл: --replay=FILE");
                    break;

                default:
                    throw new ArgumentException("Неизвестная команда: --" + name);
            }
        }

        return command;
    }

    /// <summary>Число из команды.</summary>
    private static int ParseNumber(string name, string? value)
    {
        if (value is null || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number <= 0)
        {
            throw new ArgumentException("Нужно положительное число: --" + name + "=N");
        }

        return number;
    }

    /// <summary>Зерно мутатора: десятичное или шестнадцатеричное.</summary>
    private static uint ParseSeed(string? value)
    {
        if (value is null)
        {
            throw new ArgumentException("Не указано зерно: --seed=HEX");
        }

        var text = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;

        if (!uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var seed))
        {
            throw new ArgumentException("Зерно должно быть числом: --seed=HEX");
        }

        return seed;
    }
}
