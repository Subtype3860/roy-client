using System.Text.Json;
using System.Text.Json.Nodes;

namespace Roy.Core.Protocol;

/// <summary>
/// Безопасное чтение полей JSON (§6.14): значения приходят из сети, поэтому
/// тип проверяется, а неожиданный тип даёт значение по умолчанию, а не исключение.
/// </summary>
public static class JsonRead
{
    /// <summary>Строка из узла: пустая, если поля нет или тип не строковый.</summary>
    public static string String(JsonObject? payload, string name, string fallback = "")
    {
        if (payload is null)
        {
            return fallback;
        }

        try
        {
            if (!payload.TryGetPropertyValue(name, out var node) || node is null)
            {
                return fallback;
            }

            if (node.GetValueKind() != JsonValueKind.String)
            {
                return fallback;
            }

            return node.GetValue<string>();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Объект с повторяющимися ключами или битым UTF-8 не читается (AC-13).
            return fallback;
        }
    }

    /// <summary>Целое из узла: значение по умолчанию, если поля нет или тип не числовой.</summary>
    public static int Int(JsonObject? payload, string name, int fallback = 0)
    {
        if (payload is null || !payload.TryGetPropertyValue(name, out var node) || node is null)
        {
            return fallback;
        }

        if (node is not JsonValue number)
        {
            return fallback;
        }

        return number.TryGetValue<int>(out var value) ? value : fallback;
    }

    /// <summary>Длинное целое из узла: значение по умолчанию, если поля нет или тип не числовой.</summary>
    public static long Long(JsonObject? payload, string name, long fallback = 0)
    {
        if (payload is null || !payload.TryGetPropertyValue(name, out var node) || node is null)
        {
            return fallback;
        }

        if (node is not JsonValue number)
        {
            return fallback;
        }

        return number.TryGetValue<long>(out var value) ? value : fallback;
    }

    /// <summary>Логическое значение из узла: значение по умолчанию, если типа нет.</summary>
    public static bool Bool(JsonObject? payload, string name, bool fallback = false)
    {
        if (payload is null || !payload.TryGetPropertyValue(name, out var node) || node is null)
        {
            return fallback;
        }

        if (node.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            return fallback;
        }

        return node.GetValue<bool>();
    }

    /// <summary>
    /// Объект JSON из недоверенных данных: битый JSON, повторяющиеся ключи и
    /// неверный UTF-8 дают null, а не исключение (§6.14, AC-13).
    /// </summary>
    public static JsonObject? ParseObject(ReadOnlySpan<byte> data)
    {
        try
        {
            return Materialize(JsonNode.Parse(data) as JsonObject);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Объект JSON из текста: тот же отказ вместо исключения.</summary>
    public static JsonObject? ParseObject(string text)
    {
        try
        {
            return Materialize(JsonNode.Parse(text) as JsonObject);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Имена полей материализуются при первом обращении к объекту: повторяющиеся
    /// ключи и неверный UTF-8 в именах проявляются именно тогда. Объект с таким
    /// дефектом отбраковывается целиком (AC-13).
    /// </summary>
    private static JsonObject? Materialize(JsonObject? obj)
    {
        if (obj is null)
        {
            return null;
        }

        foreach (var property in obj)
        {
            _ = property.Key;
        }

        return obj;
    }

    /// <summary>Строка из узла; null, если поля нет (в отличие от пустой строки).</summary>
    public static string? StringOrNull(JsonObject? payload, string name)
    {
        if (payload is null || !payload.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        return node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;
    }

    /// <summary>Список строк из массива: элементы нестрокового типа пропускаются.</summary>
    public static IReadOnlyList<string> Strings(JsonArray? array)
    {
        var values = new List<string>();
        if (array is null)
        {
            return values;
        }

        foreach (var node in array)
        {
            if (node is null || node.GetValueKind() != JsonValueKind.String)
            {
                continue;
            }

            values.Add(node.GetValue<string>());
        }

        return values;
    }
}
