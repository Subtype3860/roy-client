using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Roy.Core.Calls;
using Roy.Core.Channels;
using Roy.Core.Identity;
using Roy.Core.Media;
using Roy.Core.Protocol;

namespace Roy.Core.Tests.Fuzzing;

/// <summary>Находка фазера: мусор, на котором парсер упал или нарушил инвариант.</summary>
public sealed record FuzzFinding(string Seed, int Iteration, string Kind, string Detail);

/// <summary>Итог прогона фазера по одному парсеру.</summary>
public sealed record FuzzReport(IReadOnlyList<FuzzFinding> Findings, TimeSpan Elapsed);

/// <summary>
/// Фаззинг парсеров (AC-13, R15): для каждого парсера не меньше 10 000 итераций.
/// Находка — любое непредвиденное исключение, нарушение инварианта или рост
/// памяти: парсер обязан отклонять мусор, а не падать.
/// </summary>
public sealed class ParserFuzzTests
{
    /// <summary>Число итераций на парсер (AC-13: не меньше 10 000).</summary>
    private const int Iterations = 10_000;

    /// <summary>Допустимый рост памяти за прогон: больше — утечка или OOM.</summary>
    private const long MaxMemoryGrowthBytes = 64 * 1024 * 1024;

    [Fact]
    public void Фазер_на_разбор_CBOR()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserCbor, ParseCbor));
    }

    [Fact]
    public void Фазер_на_разбор_контейнера_WebM()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserWebm, ParseWebm));
    }

    [Fact]
    public void Фазер_на_разбор_контейнера_WebP()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserWebp, ParseWebp));
    }

    [Fact]
    public void Фазер_на_разбор_JSON()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserJson, ParseJson));
    }

    [Fact]
    public void Фазер_на_разбор_ссылок_и_параметров()
    {
        AssertNoFindings(Run(FuzzCorpus.ParserText, ParseText));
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

    /// <summary>
    /// Прогон фазера по одному парсеру: входы мутируются, находки собираются.
    /// </summary>
    private static FuzzReport Run(string parser, Action<byte[]> parse)
    {
        var seeds = FuzzCorpus.Seeds().Where(seed => seed.Parser == parser).ToArray();
        Assert.NotEmpty(seeds);

        var findings = new List<FuzzFinding>();
        var mutator = new FuzzMutator(0x51F3C7A1u);
        var baseline = GC.GetTotalMemory(false);
        var stopwatch = Stopwatch.StartNew();

        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var seed = seeds[iteration % seeds.Length];
            var input = mutator.Apply(seed.Data, iteration);

            try
            {
                parse(input);
            }
            catch (Exception ex) when (ex is not JsonException)
            {
                findings.Add(new FuzzFinding(seed.Name, iteration, ex.GetType().Name, ex.Message + " | " + ex.StackTrace));
                if (findings.Count >= 5)
                {
                    break;
                }
            }

            if ((iteration + 1) % 500 == 0)
            {
                var growth = GC.GetTotalMemory(false) - baseline;
                if (growth > MaxMemoryGrowthBytes)
                {
                    findings.Add(new FuzzFinding(seed.Name, iteration, "Память", "рост " + growth + " байт"));
                    break;
                }
            }
        }

        stopwatch.Stop();
        return new FuzzReport(findings, stopwatch.Elapsed);
    }

    /// <summary>Находок быть не должно, а прогон — уложиться в разумное время.</summary>
    private static void AssertNoFindings(FuzzReport report)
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

    /// <summary>CBOR: значение, сегмент журнала, указатель и головы канала.</summary>
    private static void ParseCbor(byte[] data)
    {
        Cbor.TryDecode(data, out _, out _);
        JournalSegment.TryDecode(data, out _, out _);
        SegmentPointer.TryDecode(data, out _, out _);
        ChannelHeads.TryDecode(data, out _, out _);
    }

    /// <summary>WebM: разбор контейнера и проверка профиля публикации.</summary>
    private static void ParseWebm(byte[] data)
    {
        var demuxer = new WebmDemuxer();
        if (demuxer.TryStart(data))
        {
            demuxer.Append(data);
            var timeline = demuxer.Build();

            foreach (var frame in timeline.Frames)
            {
                // Инвариант разбора: кадр лежит в файле, время неотрицательно.
                if (frame.Offset < 0 || frame.Length < 0 || frame.Offset + frame.Length > data.Length)
                {
                    throw new InvalidOperationException("кадр вышел за пределы файла");
                }

                if (frame.TimeMs < 0)
                {
                    throw new InvalidOperationException("отрицательное время кадра");
                }
            }
        }

        MediaValidator.ValidateVideo(data);
        MediaValidator.ValidateVideoSource(data);
    }

    /// <summary>WebP: разбор RIFF и проверка профиля фото.</summary>
    private static void ParseWebp(byte[] data)
    {
        var result = MediaValidator.ValidatePhoto(data);
        if (result.Accepted && (result.Width <= 0 || result.Height <= 0))
        {
            throw new InvalidOperationException("принято фото без размера");
        }
    }

    /// <summary>JSON: манифест, событие и сигналы звонка вместе с SDP.</summary>
    private static void ParseJson(byte[] data)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(Encoding.UTF8.GetString(data));
        }
        catch (JsonException)
        {
            // Битый JSON — ожидаемый отказ, а не находка.
            return;
        }

        if (node is not JsonObject payload)
        {
            return;
        }

        var manifest = ManifestDocument.ParsePayload(payload);
        if (manifest is not null && (string.IsNullOrEmpty(manifest.Channel) || manifest.Epoch < 0))
        {
            throw new InvalidOperationException("принят манифест без канала");
        }

        CallSignalCodec.TryReadOffer(payload, out _, out _);
        CallSignalCodec.TryReadAnswer(payload, out _, out _);
        CallSignalCodec.TryReadIce(payload, out _, out _);
        CallSignalCodec.TryReadHangup(payload, out _, out _);
        CallSignalCodec.TryReadEnded(payload, out _, out _);
        CallSignalCodec.TryReadReject(payload, out _, out _);
        CallSignalCodec.TryReadBusy(payload, out _, out _);
        CallSignalParser.TryParse(payload);
    }

    /// <summary>Ссылки и параметры: инвайт, перенос ключа, STUN и TURN.</summary>
    private static void ParseText(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);

        if (ChannelInvite.TryParse(text, out var invite, out _)
            && string.IsNullOrEmpty(invite!.Channel))
        {
            throw new InvalidOperationException("принят инвайт без канала");
        }

        IdentityTransfer.TryParseKeyUri(text, passphrase: null, out _, out _);
        IdentityTransfer.TryParseSignatureUri(text, out _, out _, out _);

        CallIceSettings.Parse(text.Split('\n'), out _);
    }
}
