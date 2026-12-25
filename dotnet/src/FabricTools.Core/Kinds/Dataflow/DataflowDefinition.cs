using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Parsing;

namespace FabricTools.Kinds.Dataflow;

/// <summary>Invalid local dataflow path or definition payload (Python <c>DefinitionError</c>).</summary>
public sealed class DataflowDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Pack and unpack Fabric Dataflow Gen2 definitions as Git-style folders (mirrors <c>dataflow/definition.py</c>).</summary>
public static class DataflowDefinition
{
    public const string QueryMetadataPart = "queryMetadata.json";
    public const string MashupPart = "mashup.pq";
    public const string PlatformPart = ".platform";
    public const string FormatVersion = "202502";
    private static readonly string[] RequiredParts = [QueryMetadataPart, MashupPart];
    private static readonly string[] Suffixes = [".Dataflow", ".dataflow"];

    /// <summary>
    /// Resolve <paramref name="path"/> as a <c>*.Dataflow</c> folder path: bare stems gain <c>.Dataflow</c>; existing
    /// bare folders that already hold the required parts are kept.
    /// </summary>
    public static string DetectPath(string path) =>
        LocalPaths.EnsureKindPathSuffix(
            path,
            ".Dataflow",
            Suffixes,
            p => Directory.Exists(p) && File.Exists(Path.Combine(p, QueryMetadataPart)) && File.Exists(Path.Combine(p, MashupPart)));

    /// <summary>Default Fabric display name from a local folder stem.</summary>
    public static string DisplayNameFromPath(string path)
    {
        var name = PyPath.Name(path);
        foreach (var suffix in Suffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                return name[..^suffix.Length];
            }
        }

        return name;
    }

    /// <summary>Validate a parsed <c>queryMetadata.json</c> object.</summary>
    public static JsonObject ValidateQueryMetadata(JsonNode? data, string label = QueryMetadataPart)
    {
        if (data is not JsonObject obj)
        {
            throw new DataflowDefinitionException($"{label}: expected a JSON object");
        }

        if (!PyValue.IsStr(obj["name"]) || PyValue.Str(obj["name"]).Trim().Length == 0)
        {
            throw new DataflowDefinitionException($"{label}: missing non-empty string 'name'");
        }

        var version = obj["formatVersion"];
        if (!(PyValue.IsStr(version) && PyValue.Str(version) == FormatVersion))
        {
            throw new DataflowDefinitionException(
                $"{label}: formatVersion must be '{FormatVersion}' (got {(obj.ContainsKey("formatVersion") ? PyValue.Repr(version) : "None")})");
        }

        return obj;
    }

    /// <summary>Read and validate a local <c>queryMetadata.json</c>.</summary>
    public static JsonObject LoadQueryMetadata(string path)
    {
        if (!File.Exists(path))
        {
            throw new DataflowDefinitionException($"query metadata file not found: {path}");
        }

        string text;
        try
        {
            text = PyText.DecodeUtf8Sig(File.ReadAllBytes(path));
        }
        catch (IOException exc)
        {
            throw new DataflowDefinitionException($"cannot read query metadata {path}: {exc.Message}", exc);
        }

        JsonNode? data;
        try
        {
            data = JsonNode.Parse(text);
        }
        catch (JsonException exc)
        {
            throw new DataflowDefinitionException($"invalid JSON in {path}: {exc.Message}", exc);
        }

        return ValidateQueryMetadata(data, path);
    }

    /// <summary>Ensure <paramref name="path"/> is a packable Dataflow Gen2 folder; returns the folder path.</summary>
    public static string ValidateLocal(string path)
    {
        var folder = DetectPath(path);
        if (!Directory.Exists(folder))
        {
            throw new DataflowDefinitionException($"Dataflow folder not found: {folder}");
        }

        var metadata = Path.Combine(folder, QueryMetadataPart);
        var mashup = Path.Combine(folder, MashupPart);
        if (!File.Exists(metadata))
        {
            throw new DataflowDefinitionException($"Dataflow folder is missing '{QueryMetadataPart}': {folder}");
        }

        if (!File.Exists(mashup))
        {
            throw new DataflowDefinitionException($"Dataflow folder is missing '{MashupPart}': {folder}");
        }

        LoadQueryMetadata(metadata);
        if (new FileInfo(mashup).Length == 0)
        {
            throw new DataflowDefinitionException($"Dataflow mashup is empty: {mashup}");
        }

        return folder;
    }

    /// <summary>Definition object from a local folder: metadata, mashup, optional <c>.platform</c>, then <c>*.mdf</c>.</summary>
    public static JsonObject PackDefinition(string path)
    {
        var parts = new JsonArray();
        foreach (var (name, payload) in FolderPayloadList(ValidateLocal(path)))
        {
            parts.Add(DefinitionParts.EncodePart(name, payload));
        }

        return new JsonObject { ["parts"] = parts };
    }

    /// <summary>Write a definition response into <paramref name="destination"/>; returns the folder written.</summary>
    public static string UnpackDefinition(JsonObject definition, string destination)
    {
        var decoded = DecodeParts(definition);
        var byName = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (relative, payload) in decoded)
        {
            byName[PyPath.Name(relative)] = payload;
        }

        var missing = RequiredParts.Where(name => !byName.ContainsKey(name)).ToList();
        if (missing.Count > 0)
        {
            throw new DataflowDefinitionException("Definition is missing required part(s): " + string.Join(", ", missing));
        }

        JsonNode? metadata;
        try
        {
            metadata = JsonNode.Parse(PyText.DecodeUtf8Sig(byName[QueryMetadataPart]));
        }
        catch (JsonException exc)
        {
            throw new DataflowDefinitionException($"Invalid remote {QueryMetadataPart}: {exc.Message}", exc);
        }

        ValidateQueryMetadata(metadata, $"remote {QueryMetadataPart}");
        Directory.CreateDirectory(destination);
        foreach (var (relative, payload) in decoded)
        {
            File.WriteAllBytes(Path.Combine(destination, PyPath.Name(relative)), payload);
        }

        return destination;
    }

    /// <summary>True when the definition includes a <c>.platform</c> part.</summary>
    public static bool DefinitionHasPlatform(JsonObject definition) =>
        definition["parts"] is JsonArray parts
        && parts.Any(p => p is JsonObject o && PyPath.Name(o["path"] is JsonValue v ? v.ToString() : string.Empty) == PlatformPart);

    /// <summary>Decoded parts as <c>{file name: bytes}</c> (last wins).</summary>
    public static Dictionary<string, byte[]> PartPayloads(JsonObject definition)
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (relative, payload) in DecodeParts(definition))
        {
            payloads[PyPath.Name(relative)] = payload;
        }

        return payloads;
    }

    /// <summary>Packable local parts as <c>{file name: bytes}</c>.</summary>
    public static Dictionary<string, byte[]> FolderPayloads(string path) =>
        FolderPayloadList(ValidateLocal(path)).ToDictionary(p => p.Name, p => p.Payload, StringComparer.Ordinal);

    public static string DefinitionToDiffText(JsonObject definition) => PayloadsToDiffText(PartPayloads(definition));

    public static string FolderToDiffText(string path) => PayloadsToDiffText(FolderPayloads(path));

    /// <summary>Deterministic multi-section text: <c>=== name ===</c> then the normalized part, names in code-point order.</summary>
    public static string PayloadsToDiffText(IReadOnlyDictionary<string, byte[]> payloads)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var name in payloads.Keys.Order(PyText.Comparer))
        {
            sb.Append("=== ").Append(name).Append(" ===\n").Append(NormalizePartText(name, payloads[name]));
        }

        return sb.ToString();
    }

    private static string NormalizePartText(string name, byte[] payload)
    {
        var text = PartText.Decode(payload);
        var lower = name.ToLowerInvariant();
        if (lower.EndsWith(".json", StringComparison.Ordinal) || lower == PlatformPart || lower.EndsWith(".mdf", StringComparison.Ordinal))
        {
            return PartText.PrettySortedJson(text) ?? PartText.WithNewline(text);
        }

        return PartText.WithNewline(text);
    }

    private static List<(string Name, byte[] Payload)> FolderPayloadList(string folder)
    {
        var list = new List<(string, byte[])>
        {
            (QueryMetadataPart, File.ReadAllBytes(Path.Combine(folder, QueryMetadataPart))),
            (MashupPart, File.ReadAllBytes(Path.Combine(folder, MashupPart))),
        };
        var platform = Path.Combine(folder, PlatformPart);
        if (File.Exists(platform))
        {
            list.Add((PlatformPart, File.ReadAllBytes(platform)));
        }

        // Python sorted(glob("*.mdf")): Windows paths order case-insensitively. Filter by suffix because
        // .NET's "*.mdf" pattern also matches longer extensions.
        var mdfs = Directory.EnumerateFiles(folder)
            .Where(f => f.EndsWith(".mdf", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => PyPath.Name(f).ToLowerInvariant(), PyText.Comparer);
        list.AddRange(mdfs.Select(f => (PyPath.Name(f), File.ReadAllBytes(f))));
        return list;
    }

    private static List<(string Path, byte[] Payload)> DecodeParts(JsonObject definition)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new DataflowDefinitionException("Definition response has no parts");
        }

        try
        {
            return [.. parts.Select(DefinitionParts.DecodePart)];
        }
        catch (DefinitionPartsException exc)
        {
            throw new DataflowDefinitionException(exc.Message, exc);
        }
    }
}
