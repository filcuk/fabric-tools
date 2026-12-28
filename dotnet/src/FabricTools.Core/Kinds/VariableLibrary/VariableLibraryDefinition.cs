using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Parsing;

namespace FabricTools.Kinds.VariableLibrary;

/// <summary>Invalid local Variable Library path or definition payload (Python <c>DefinitionError</c>).</summary>
public sealed class VariableLibraryDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Pack and unpack Fabric Variable Library definitions (mirrors <c>variable_library/definition.py</c>): known parts
/// only, legacy <c>valueSet/</c> normalized to <c>valueSets/</c>.
/// </summary>
public static class VariableLibraryDefinition
{
    public const string VariablesPart = "variables.json";
    public const string SettingsPart = "settings.json";
    public const string PlatformPart = ".platform";
    public const string ValueSetsDir = "valueSets";
    public const string LegacyValueSetDir = "valueSet";
    private static readonly string[] RequiredParts = [VariablesPart, SettingsPart];

    /// <summary>Names ending in <c>.variablelibrary</c> (any case) are kept; bare stems gain <c>.VariableLibrary</c>.</summary>
    public static string DetectPath(string path) =>
        PyPath.Name(path).EndsWith(".variablelibrary", StringComparison.OrdinalIgnoreCase)
            ? path
            : LocalPaths.EnsureKindPathSuffix(
                path,
                ".VariableLibrary",
                [".VariableLibrary", ".variablelibrary"],
                p => Directory.Exists(p) && RequiredParts.All(name => File.Exists(Path.Combine(p, name))));

    /// <summary>Default Fabric display name (strips a case-insensitive <c>.VariableLibrary</c>).</summary>
    public static string DisplayNameFromPath(string path)
    {
        var name = PyPath.Name(path);
        return name.EndsWith(".variablelibrary", StringComparison.OrdinalIgnoreCase) ? name[..^".VariableLibrary".Length] : name;
    }

    /// <summary>Decode JSON and require an object at its root.</summary>
    public static JsonObject ValidateJsonObject(byte[] payload, string label)
    {
        JsonNode? data;
        try
        {
            data = JsonNode.Parse(PyText.DecodeUtf8Sig(payload));
        }
        catch (Exception exc) when (exc is JsonException or DecoderFallbackException)
        {
            throw new VariableLibraryDefinitionException($"invalid JSON in {label}: {exc.Message}", exc);
        }

        return data as JsonObject ?? throw new VariableLibraryDefinitionException($"{label}: expected a JSON object");
    }

    /// <summary>Ensure <paramref name="path"/> is a packable folder: required parts present and every JSON part an object.</summary>
    public static string ValidateLocal(string path)
    {
        var folder = DetectPath(path);
        if (!Directory.Exists(folder))
        {
            throw new VariableLibraryDefinitionException($"Variable Library folder not found: {folder}");
        }

        foreach (var required in RequiredParts)
        {
            if (!File.Exists(Path.Combine(folder, required)))
            {
                throw new VariableLibraryDefinitionException($"Variable Library folder is missing '{required}': {folder}");
            }
        }

        foreach (var file in RequiredParts.Select(name => Path.Combine(folder, name)).Concat(ValueSetFiles(folder)))
        {
            ValidateJsonObject(File.ReadAllBytes(file), file);
        }

        return folder;
    }

    /// <summary>Definition: required parts, value sets as <c>valueSets/{name}</c>, then optional <c>.platform</c>.</summary>
    public static JsonObject PackDefinition(string path)
    {
        var folder = ValidateLocal(path);
        var parts = new JsonArray([.. RequiredParts.Select(name => DefinitionParts.EncodePart(name, File.ReadAllBytes(Path.Combine(folder, name))))]);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in ValueSetFiles(folder))
        {
            var normalized = $"{ValueSetsDir}/{PyPath.Name(file)}";
            if (!seen.Add(normalized.ToLowerInvariant()))
            {
                throw new VariableLibraryDefinitionException($"duplicate Variable Library value set after normalization: {normalized}");
            }

            parts.Add(DefinitionParts.EncodePart(normalized, File.ReadAllBytes(file)));
        }

        var platform = Path.Combine(folder, PlatformPart);
        if (File.Exists(platform))
        {
            parts.Add(DefinitionParts.EncodePart(PlatformPart, File.ReadAllBytes(platform)));
        }

        return new JsonObject { ["parts"] = parts };
    }

    /// <summary>Write recognized parts to <paramref name="destination"/>, removing files of a legacy <c>valueSet/</c> folder.</summary>
    public static string UnpackDefinition(JsonObject definition, string destination)
    {
        var payloads = PartPayloads(definition);
        foreach (var required in RequiredParts)
        {
            if (!payloads.TryGetValue(required, out var payload))
            {
                throw new VariableLibraryDefinitionException($"Definition is missing required part: {required}");
            }

            ValidateJsonObject(payload, $"remote {required}");
        }

        foreach (var (path, payload) in payloads.Where(p => p.Key.StartsWith(ValueSetsDir + "/", StringComparison.Ordinal)))
        {
            ValidateJsonObject(payload, $"remote {path}");
        }

        Directory.CreateDirectory(destination);
        var legacy = Path.Combine(destination, LegacyValueSetDir);
        if (Directory.Exists(legacy))
        {
            foreach (var child in Directory.EnumerateFiles(legacy))
            {
                File.Delete(child);
            }

            try
            {
                Directory.Delete(legacy);
            }
            catch (IOException)
            {
            }
        }

        foreach (var (path, payload) in payloads)
        {
            var output = Path.Combine(destination, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllBytes(output, payload);
        }

        return destination;
    }

    /// <summary>True when the definition includes a top-level <c>.platform</c> part.</summary>
    public static bool DefinitionHasPlatform(JsonObject definition) =>
        definition["parts"] is JsonArray parts
        && parts.Any(p => p is JsonObject o && o["path"] is JsonValue v && v.ToString().Replace('\\', '/') == PlatformPart);

    /// <summary>Recognized parts (legacy value-set paths normalized), in part order; unknown parts are dropped.</summary>
    public static Dictionary<string, byte[]> PartPayloads(JsonObject definition)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new VariableLibraryDefinitionException("Definition response has no parts");
        }

        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            (string Path, byte[] Payload) decoded;
            try
            {
                decoded = DefinitionParts.DecodePart(part);
            }
            catch (DefinitionPartsException exc)
            {
                throw new VariableLibraryDefinitionException(exc.Message, exc);
            }

            if (NormalizeKnownPath(decoded.Path) is { } normalized)
            {
                payloads[normalized] = decoded.Payload;
            }
        }

        return payloads;
    }

    public static string FolderToDiffText(string path) => PartsToDiffText(PackDefinition(path));

    public static string DefinitionToDiffText(JsonObject definition) => PartsToDiffText(definition);

    /// <summary><c>--- path</c> sections (lower-cased path order, <c>.platform</c> excluded) of pretty-sorted JSON.</summary>
    public static string PartsToDiffText(JsonObject definition)
    {
        var payloads = PartPayloads(definition);
        foreach (var required in RequiredParts)
        {
            if (!payloads.ContainsKey(required))
            {
                throw new VariableLibraryDefinitionException($"Definition is missing required part: {required}");
            }
        }

        var rendered = payloads
            .Where(p => p.Key != PlatformPart)
            .Select(p => (Path: p.Key, Body: PyJson.Dumps(ValidateJsonObject(p.Value, p.Key), indent: 2, sortKeys: true) + "\n"))
            .OrderBy(r => r.Path.ToLowerInvariant(), PyText.Comparer)
            .ThenBy(r => r.Path, PyText.Comparer);
        var sb = new StringBuilder();
        foreach (var (path, body) in rendered)
        {
            sb.Append("--- ").Append(path).Append('\n').Append(body);
        }

        return sb.ToString();
    }

    private static List<string> ValueSetFiles(string folder)
    {
        var files = new List<string>();
        foreach (var name in new[] { ValueSetsDir, LegacyValueSetDir })
        {
            var directory = Path.Combine(folder, name);
            if (Directory.Exists(directory))
            {
                files.AddRange(Directory.EnumerateFiles(directory).Where(f => PyPath.Suffix(f).Equals(".json", StringComparison.OrdinalIgnoreCase)));
            }
        }

        return [.. files.OrderBy(f => PyPath.Name(f).ToLowerInvariant(), PyText.Comparer).ThenBy(PyPath.Name, PyText.Comparer)];
    }

    private static string? NormalizeKnownPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (normalized is VariablesPart or SettingsPart or PlatformPart)
        {
            return normalized;
        }

        var pieces = normalized.Split('/');
        return pieces.Length == 2
            && pieces[0] is ValueSetsDir or LegacyValueSetDir
            && pieces[1].EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            && pieces[1] is not ("" or "." or "..")
            ? $"{ValueSetsDir}/{pieces[1]}"
            : null;
    }
}
