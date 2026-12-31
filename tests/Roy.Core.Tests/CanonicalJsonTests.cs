using System.Text.Json;
using System.Text.Json.Nodes;
using Roy.Core.Protocol;

namespace Roy.Core.Tests;

public sealed class CanonicalJsonTests
{
    [Fact]
    public void Объект_сортирует_ключи_по_кодовым_единицам_UTF16()
    {
        var obj = new JsonObject { ["b"] = 1, ["A"] = 2, ["a"] = 3, ["_"] = 4 };

        Assert.Equal("{\"A\":2,\"_\":4,\"a\":3,\"b\":1}", CanonicalJson.SerializeToString(obj));
    }

    [Fact]
    public void Канонизация_не_оставляет_пробелов()
    {
        var obj = new JsonObject
        {
            ["nested"] = new JsonObject { ["x"] = 1 },
            ["list"] = new JsonArray(1, 2, 3),
        };

        Assert.DoesNotContain(" ", CanonicalJson.SerializeToString(obj));
    }

    [Fact]
    public void Строки_экранируются_минимально()
    {
        var obj = new JsonObject { ["t"] = "a\"b\\c\nd\u0001e" };

        Assert.Equal("{\"t\":\"a\\\"b\\\\c\\nd\\u0001e\"}", CanonicalJson.SerializeToString(obj));
    }

    [Fact]
    public void Не_ASCII_символы_остаются_как_есть()
    {
        var obj = new JsonObject { ["t"] = "Привет" };

        Assert.Equal("{\"t\":\"Привет\"}", CanonicalJson.SerializeToString(obj));
    }

    [Fact]
    public void Эталонные_векторы_из_файла_воспроизводятся_дословно()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestVectors", "canonicalization.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;

        Assert.Equal("Эталонные векторы канонизации (RFC 8785). Фиксируют проводной формат событий (§5.3, §13).",
            root.GetProperty("description").GetString());

        var checkedCases = 0;
        foreach (var testCase in root.GetProperty("cases").EnumerateArray())
        {
            var input = JsonNode.Parse(testCase.GetProperty("input").GetRawText());
            var expected = testCase.GetProperty("expected").GetString();

            Assert.Equal(expected, CanonicalJson.SerializeToString(input));
            checkedCases++;
        }

        Assert.True(checkedCases >= 4, "Ожидалось не менее четырёх эталонных векторов.");
    }
}