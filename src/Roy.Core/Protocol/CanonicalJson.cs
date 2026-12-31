using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Roy.Core.Protocol;

/// <summary>
/// Канонизация подписываемого представления события по RFC 8785 (JCS):
/// без пробелов, свойства объектов отсортированы по кодовым единицам UTF-16,
/// строки экранируются минимально, числа — в инвариантной культуре.
/// </summary>
public static class CanonicalJson
{
    public static byte[] Serialize(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(node, sb);
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public static string SerializeToString(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(node, sb);
        return sb.ToString();
    }

    private static void Write(JsonNode? node, StringBuilder sb)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                break;

            case JsonObject obj:
                sb.Append('{');
                var first = true;
                foreach (var property in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        sb.Append(',');
                    }

                    first = false;
                    WriteString(property.Key, sb);
                    sb.Append(':');
                    Write(property.Value, sb);
                }

                sb.Append('}');
                break;

            case JsonArray array:
                sb.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    Write(array[i], sb);
                }

                sb.Append(']');
                break;

            case JsonValue value:
                WriteValue(value, sb);
                break;
        }
    }

    private static void WriteValue(JsonValue value, StringBuilder sb)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            case JsonValueKind.Null:
                sb.Append("null");
                break;
            case JsonValueKind.String:
                WriteString(value.GetValue<string>(), sb);
                break;
            case JsonValueKind.Number:
            {
                // JsonValue хранит исходный тип и конвертирует только в него: перебираем явно.
                if (value.TryGetValue<int>(out var int32))
                {
                    sb.Append(int32.ToString(CultureInfo.InvariantCulture));
                }
                else if (value.TryGetValue<long>(out var int64))
                {
                    sb.Append(int64.ToString(CultureInfo.InvariantCulture));
                }
                else if (value.TryGetValue<ulong>(out var uint64))
                {
                    sb.Append(uint64.ToString(CultureInfo.InvariantCulture));
                }
                else if (value.TryGetValue<double>(out var number))
                {
                    WriteDouble(number, sb);
                }
                else if (value.TryGetValue<decimal>(out var decimalValue))
                {
                    sb.Append(decimalValue.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    sb.Append(value.ToString());
                }

                break;
            }
            default:
                WriteString(value.ToString(), sb);
                break;
        }
    }

    private static void WriteDouble(double value, StringBuilder sb)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "NaN и бесконечность недопустимы в каноническом JSON.");
        }

        sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
    }

    private static void WriteString(string value, StringBuilder sb)
    {
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        sb.Append('"');
    }
}