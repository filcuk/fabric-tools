using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;

namespace FabricTools.Definitions;

/// <summary>Stable text for definition-part diffs (the <c>_normalize_part_text</c> helpers in the compare modules).</summary>
public static class PartText
{
    /// <summary>UTF-8 (BOM stripped) with <c>\r\n</c> / <c>\r</c> turned into <c>\n</c>.</summary>
    public static string Decode(byte[] payload) =>
        PyText.DecodeUtf8Sig(payload).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>Ensure a trailing newline.</summary>
    public static string WithNewline(string text) => text.EndsWith('\n') ? text : text + "\n";

    /// <summary>
    /// <c>json.dumps(json.loads(text), indent=2, ensure_ascii=False, sort_keys=True) + "\n"</c>, or null when
    /// <paramref name="text"/> is not JSON.
    /// </summary>
    public static string? PrettySortedJson(string text)
    {
        JsonNode? data;
        try
        {
            data = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }

        return PyJson.Dumps(data, indent: 2, sortKeys: true) + "\n";
    }
}
