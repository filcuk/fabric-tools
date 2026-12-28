using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FabricTools.Compat;

/// <summary>
/// <c>json.dumps(value, indent=…, ensure_ascii=False)</c> byte-for-byte, so files written by
/// the Python and .NET builds compare equal (manifest "rewrite only when content changed").
/// Numbers are re-rendered like Python (<c>int</c> canonical, <c>float</c> via <c>repr</c>).
/// </summary>
public static class PyJson
{
    /// <summary><c>json.dumps(node, indent=indent, ensure_ascii=False, sort_keys=sortKeys)</c>.</summary>
    public static string Dumps(JsonNode? node, int indent = 2, bool sortKeys = false)
    {
        var sb = new StringBuilder();
        Write(sb, node, indent, 0, sortKeys);
        return sb.ToString();
    }

    /// <summary><c>json.dumps(node, ensure_ascii=False)</c>: one line, <c>", "</c> / <c>": "</c> separators.</summary>
    public static string DumpsCompact(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(sb, node, null, 0, sortKeys: false);
        return sb.ToString();
    }

    /// <summary><c>json.dumps(node, ensure_ascii=False, separators=(",", ":"))</c>.</summary>
    public static string DumpsMinified(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(sb, node, null, 0, sortKeys: false, spaced: false);
        return sb.ToString();
    }

    /// <summary>Python <c>repr(float)</c> (shortest round-trip, scientific outside 1e-4 ≤ |x| &lt; 1e16).</summary>
    public static string FloatRepr(double value)
    {
        if (double.IsNaN(value))
        {
            return "NaN";
        }

        if (double.IsInfinity(value))
        {
            return value > 0 ? "Infinity" : "-Infinity";
        }

        var text = value.ToString("R", CultureInfo.InvariantCulture);
        var negative = text.StartsWith('-');
        if (negative)
        {
            text = text[1..];
        }

        string digits;
        int point;
        var e = text.IndexOfAny(['E', 'e']);
        var mantissa = e >= 0 ? text[..e] : text;
        var exponent = e >= 0 ? int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : 0;
        var dot = mantissa.IndexOf('.', StringComparison.Ordinal);
        digits = mantissa.Replace(".", string.Empty, StringComparison.Ordinal);
        point = (dot >= 0 ? dot : mantissa.Length) + exponent;

        var lead = digits.Length - digits.TrimStart('0').Length;
        digits = digits[lead..];
        point -= lead;
        digits = digits.TrimEnd('0');
        var sign = negative ? "-" : string.Empty;
        if (digits.Length == 0)
        {
            return sign + "0.0";
        }

        var sci = point - 1;
        if (sci is >= -4 and < 16)
        {
            if (point <= 0)
            {
                return $"{sign}0.{new string('0', -point)}{digits}";
            }

            if (point >= digits.Length)
            {
                return $"{sign}{digits}{new string('0', point - digits.Length)}.0";
            }

            return $"{sign}{digits[..point]}.{digits[point..]}";
        }

        var frac = digits.Length > 1 ? "." + digits[1..] : string.Empty;
        var expSign = sci < 0 ? "-" : "+";
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{digits[0]}{frac}e{expSign}{Math.Abs(sci):00}");
    }

    private static void Write(StringBuilder sb, JsonNode? node, int? indent, int level, bool sortKeys, bool spaced = true)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                break;
            case JsonObject obj:
                if (obj.Count == 0)
                {
                    sb.Append("{}");
                    break;
                }

                sb.Append('{');
                var firstKey = true;
                // Python sort_keys orders by code point.
                IEnumerable<KeyValuePair<string, JsonNode?>> entries = sortKeys ? obj.OrderBy(e => e.Key, PyText.Comparer) : obj;
                foreach (var (key, value) in entries)
                {
                    Separator(sb, firstKey, indent, level + 1, spaced);
                    firstKey = false;
                    WriteString(sb, key);
                    sb.Append(spaced ? ": " : ":");
                    Write(sb, value, indent, level + 1, sortKeys, spaced);
                }

                Close(sb, indent, level);
                sb.Append('}');
                break;
            case JsonArray arr:
                if (arr.Count == 0)
                {
                    sb.Append("[]");
                    break;
                }

                sb.Append('[');
                for (var i = 0; i < arr.Count; i++)
                {
                    Separator(sb, i == 0, indent, level + 1, spaced);
                    Write(sb, arr[i], indent, level + 1, sortKeys, spaced);
                }

                Close(sb, indent, level);
                sb.Append(']');
                break;
            case JsonValue value:
                WriteValue(sb, value);
                break;
            default:
                throw new NotSupportedException(node.GetType().Name);
        }
    }

    private static void Separator(StringBuilder sb, bool first, int? indent, int level, bool spaced)
    {
        if (indent is { } n)
        {
            sb.Append(first ? "\n" : ",\n").Append(' ', n * level);
        }
        else if (!first)
        {
            sb.Append(spaced ? ", " : ",");
        }
    }

    private static void Close(StringBuilder sb, int? indent, int level)
    {
        if (indent is { } n)
        {
            sb.Append('\n').Append(' ', n * level);
        }
    }

    private static string NumberText(JsonValue value)
    {
        var raw = value.ToJsonString();
        if (raw.AsSpan().IndexOfAny(".eE") < 0)
        {
            return System.Numerics.BigInteger.Parse(raw, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        }

        return FloatRepr(double.Parse(raw, CultureInfo.InvariantCulture));
    }

    private static void WriteValue(StringBuilder sb, JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                WriteString(sb, value.GetValue<string>());
                break;
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            case JsonValueKind.Null:
                sb.Append("null");
                break;
            case JsonValueKind.Number:
                sb.Append(NumberText(value));
                break;
            default:
                sb.Append(value.ToJsonString());
                break;
        }
    }

    private static void WriteString(StringBuilder sb, string text)
    {
        sb.Append('"');
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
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
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case < ' ':
                    sb.Append(CultureInfo.InvariantCulture, $"\\u{(int)ch:x4}");
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        sb.Append('"');
    }
}
