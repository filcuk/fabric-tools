using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FabricTools.Compat;

/// <summary>
/// <c>json.dumps(value, indent=2, ensure_ascii=False)</c> byte-for-byte, so files written by
/// the Python and .NET builds compare equal (manifest "rewrite only when content changed").
/// </summary>
public static class PyJson
{
    public static string Dumps(JsonNode? node, int indent = 2)
    {
        var sb = new StringBuilder();
        Write(sb, node, indent, 0);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, JsonNode? node, int indent, int level)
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
                foreach (var (key, value) in obj)
                {
                    sb.Append(firstKey ? "\n" : ",\n").Append(' ', indent * (level + 1));
                    firstKey = false;
                    WriteString(sb, key);
                    sb.Append(": ");
                    Write(sb, value, indent, level + 1);
                }

                sb.Append('\n').Append(' ', indent * level).Append('}');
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
                    sb.Append(i == 0 ? "\n" : ",\n").Append(' ', indent * (level + 1));
                    Write(sb, arr[i], indent, level + 1);
                }

                sb.Append('\n').Append(' ', indent * level).Append(']');
                break;
            case JsonValue value:
                WriteValue(sb, value);
                break;
            default:
                throw new NotSupportedException(node.GetType().Name);
        }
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
