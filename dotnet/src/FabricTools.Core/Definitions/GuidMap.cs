using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FabricTools.Compat;
using FabricTools.Parsing;

namespace FabricTools.Definitions;

/// <summary>Invalid GUID map file or pairing.</summary>
public sealed class GuidMapException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>One loaded GUID map and the path it came from.</summary>
public sealed record GuidMapSpec(string Path, IReadOnlyDictionary<string, string> Mapping);

/// <summary>Load and apply cross-workspace GUID remapping (<c>--remap</c> / <c>-r</c>; mirrors <c>guid_map.py</c>).</summary>
public static partial class GuidMap
{
    /// <summary>Metadata part: logicalId remapping is rarely desired for promote.</summary>
    private static readonly HashSet<string> SkipPartNames = new(StringComparer.Ordinal) { ".platform" };

    /// <summary>Known binary / non-text parts.</summary>
    private static readonly string[] BinarySuffixes = [".whl"];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();

    /// <summary>Load a flat JSON object of source GUID to target GUID (normalized lowercase).</summary>
    public static Dictionary<string, string> Load(string path)
    {
        var p = PyPath.Normalize(path);
        if (!File.Exists(path))
        {
            throw new GuidMapException($"GUID map file not found: {p}");
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8); // strips a UTF-8 BOM like utf-8-sig
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            throw new GuidMapException($"cannot read GUID map {p}: {exc.Message}", exc);
        }

        // Python json.loads keeps the last duplicate key (at the first key's position).
        var entries = new List<(string Key, JsonElement Value)>();
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new GuidMapException($"GUID map {p}: expected a JSON object");
            }

            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var value = prop.Value.Clone();
                if (index.TryGetValue(prop.Name, out var at))
                {
                    entries[at] = (prop.Name, value);
                }
                else
                {
                    index[prop.Name] = entries.Count;
                    entries.Add((prop.Name, value));
                }
            }
        }
        catch (JsonException exc)
        {
            throw new GuidMapException($"invalid JSON in GUID map {p}: {exc.Message}", exc);
        }

        if (entries.Count == 0)
        {
            throw new GuidMapException($"GUID map {p}: map is empty");
        }

        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawKey, rawValue) in entries)
        {
            var key = ParseGuid(rawKey, $"key in {p}");
            if (rawValue.ValueKind != JsonValueKind.String)
            {
                throw new GuidMapException($"GUID map {p}: value for {PyRepr.Str(rawKey)} must be a GUID string");
            }

            var value = ParseGuid(rawValue.GetString()!, $"value for {PyRepr.Str(rawKey)} in {p}");
            if (mapping.TryGetValue(key, out var existing) && existing != value)
            {
                throw new GuidMapException($"GUID map {p}: duplicate key {key} with conflicting values");
            }

            mapping[key] = value;
        }

        return mapping;
    }

    /// <summary>
    /// Parse <c>--remap</c> / <c>-r</c> paths and pair 1:1 or broadcast one file to all targets.
    /// Returns one spec (or null) per target.
    /// </summary>
    public static List<GuidMapSpec?> Resolve(IReadOnlyList<string>? remapValues, int targetCount)
    {
        if (remapValues is null || remapValues.Count == 0)
        {
            return [.. Enumerable.Repeat<GuidMapSpec?>(null, Math.Max(targetCount, 0))];
        }

        if (targetCount < 1)
        {
            throw new GuidMapException("--remap / -r requires at least one target");
        }

        var paths = remapValues.SelectMany(EndpointParser.SplitCsv).Select(PyPath.Normalize).ToList();
        if (paths.Count == 0)
        {
            throw new GuidMapException("empty --remap / -r value");
        }

        var specs = paths.Select(path => new GuidMapSpec(path, Load(path))).ToList();
        if (specs.Count == targetCount)
        {
            return [.. specs];
        }

        if (specs.Count == 1 && targetCount > 1)
        {
            return [.. Enumerable.Repeat<GuidMapSpec?>(specs[0], targetCount)];
        }

        throw new GuidMapException(
            $"target/remap count mismatch: {targetCount} target(s), {specs.Count} remap file(s). " +
            "Use equal counts, or one remap file to broadcast to all targets.");
    }

    /// <summary>
    /// Deep copy of <paramref name="definition"/> with GUID replacements in UTF-8 text parts
    /// (case-insensitive). Skips <c>.platform</c> and binary suffixes; does not mutate the input.
    /// </summary>
    public static (JsonObject Definition, int Replacements) ApplyToDefinition(
        JsonObject definition, IReadOnlyDictionary<string, string> mapping)
    {
        if (mapping.Count == 0)
        {
            return ((JsonObject)definition.DeepClone(), 0);
        }

        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new GuidMapException("Definition has no parts to remap");
        }

        var newParts = new JsonArray();
        var total = 0;
        foreach (var part in parts)
        {
            if (part is not JsonObject)
            {
                newParts.Add(part?.DeepClone());
                continue;
            }

            string path;
            byte[] payload;
            try
            {
                (path, payload) = DefinitionParts.DecodePart(part);
            }
            catch (DefinitionPartsException)
            {
                newParts.Add(part.DeepClone());
                continue;
            }

            var name = PyPath.Name(path);
            if (SkipPartNames.Contains(name) || BinarySuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            {
                newParts.Add(DefinitionParts.EncodePart(path, payload));
                continue;
            }

            string text;
            try
            {
                text = StrictUtf8.GetString(payload);
            }
            catch (DecoderFallbackException)
            {
                newParts.Add(DefinitionParts.EncodePart(path, payload));
                continue;
            }

            var (rewritten, count) = ReplaceGuidsInText(text, mapping);
            total += count;
            newParts.Add(DefinitionParts.EncodePart(path, StrictUtf8.GetBytes(rewritten)));
        }

        var output = (JsonObject)definition.DeepClone();
        output["parts"] = newParts;
        return (output, total);
    }

    /// <summary>Replace GUID tokens in <paramref name="text"/> using a lowercase-keyed mapping.</summary>
    public static (string Text, int Count) ReplaceGuidsInText(string text, IReadOnlyDictionary<string, string> mapping)
    {
        if (mapping.Count == 0)
        {
            return (text, 0);
        }

        var count = 0;
        var result = GuidRegex().Replace(text, match =>
        {
            if (mapping.TryGetValue(match.Value.ToLowerInvariant(), out var replacement))
            {
                count++;
                return replacement;
            }

            return match.Value;
        });
        return (result, count);
    }

    /// <summary>One confirm/dry-run line describing applied GUID remaps, or null.</summary>
    public static string? ConfirmLine(IReadOnlyList<GuidMapSpec?>? specs)
    {
        if (specs is null || specs.Count == 0 || specs.All(s => s is null))
        {
            return null;
        }

        var concrete = specs.OfType<GuidMapSpec>().ToList();
        var paths = concrete.Select(s => s.Path).ToList();
        if (paths.Distinct(StringComparer.Ordinal).Count() == 1 && concrete.Count == specs.Count)
        {
            var n = concrete[0].Mapping.Count;
            return $"GUID remap: {paths[0]} ({n} entr{(n == 1 ? "y" : "ies")}; source GUID → target GUID in definition text).";
        }

        return "GUID remaps: " + string.Join("; ", specs.Select(s => s is null ? "(none)" : $"{s.Path} ({s.Mapping.Count})"));
    }

    private static string ParseGuid(string value, string what)
    {
        if (PyUuid.TryNormalize(value.Trim(), out var normalized))
        {
            return normalized;
        }

        throw new GuidMapException($"invalid GUID for {what}: {PyRepr.Str(value)}");
    }
}
