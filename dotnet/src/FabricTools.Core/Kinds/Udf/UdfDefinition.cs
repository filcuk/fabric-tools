using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Parsing;

namespace FabricTools.Kinds.Udf;

/// <summary>Invalid local UDF path or definition payload (Python <c>DefinitionError</c>).</summary>
public sealed class UdfDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Pack and unpack Fabric User Data Function definitions (mirrors <c>udf/definition.py</c>).</summary>
public static class UdfDefinition
{
    public const string PlatformPart = ".platform";
    public const string DefinitionJsonPart = "definition.json";
    public const string FunctionAppPart = "function_app.py";
    public const string FunctionsJsonPart = "resources/functions.json";

    // Git integration docs sometimes use alternate file names; they are normalized to the REST paths.
    private static readonly string[] DefinitionJsonAliases = [DefinitionJsonPart, "definitions.json"];
    private static readonly string[] FunctionAppAliases = [FunctionAppPart, "function-app.py"];
    private static readonly string[] FunctionsJsonAliases = [FunctionsJsonPart, "resources\\functions.json"];
    private static readonly string[] Suffixes = [".UserDataFunction", ".userdatafunction"];

    /// <summary>Bare stems gain <c>.UserDataFunction</c>; existing bare folders holding the required parts are kept.</summary>
    public static string DetectPath(string path) =>
        LocalPaths.EnsureKindPathSuffix(
            path,
            ".UserDataFunction",
            Suffixes,
            p => Directory.Exists(p)
                && ResolveLocalFile(p, DefinitionJsonAliases) is not null
                && ResolveLocalFile(p, FunctionAppAliases) is not null
                && ResolveLocalFile(p, FunctionsJsonAliases) is not null);

    /// <summary>Default Fabric display name from a local folder (Python <c>Path.stem</c> when there is no kind suffix).</summary>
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

        return PyPath.Stem(path);
    }

    /// <summary>Ensure <paramref name="path"/> is a packable UDF folder; returns the folder path.</summary>
    public static string ValidateLocal(string path)
    {
        var folder = DetectPath(path);
        if (!Directory.Exists(folder))
        {
            throw new UdfDefinitionException($"UDF folder not found: {folder}");
        }

        foreach (var (aliases, part) in new[]
        {
            (DefinitionJsonAliases, DefinitionJsonPart), (FunctionAppAliases, FunctionAppPart), (FunctionsJsonAliases, FunctionsJsonPart),
        })
        {
            if (ResolveLocalFile(folder, aliases) is null)
            {
                throw new UdfDefinitionException($"UDF folder is missing '{part}': {folder}");
            }
        }

        return folder;
    }

    /// <summary>
    /// Definition from a local folder: <c>definition.json</c>, <c>function_app.py</c>, <c>resources/functions.json</c>
    /// (aliases normalized), optional <c>.platform</c>, then <c>privateLibraries/*.whl</c>.
    /// </summary>
    public static JsonObject PackDefinition(string path)
    {
        var folder = ValidateLocal(path);
        var parts = new JsonArray
        {
            DefinitionParts.EncodePart(DefinitionJsonPart, File.ReadAllBytes(ResolveLocalFile(folder, DefinitionJsonAliases)!)),
            DefinitionParts.EncodePart(FunctionAppPart, File.ReadAllBytes(ResolveLocalFile(folder, FunctionAppAliases)!)),
            DefinitionParts.EncodePart(FunctionsJsonPart, File.ReadAllBytes(ResolveLocalFile(folder, FunctionsJsonAliases)!)),
        };
        var platform = Path.Combine(folder, PlatformPart);
        if (File.Exists(platform))
        {
            parts.Add(DefinitionParts.EncodePart(PlatformPart, File.ReadAllBytes(platform)));
        }

        var privateDir = Path.Combine(folder, "privateLibraries");
        if (Directory.Exists(privateDir))
        {
            // Python sorted(glob("*.whl")): Windows paths order case-insensitively; .NET "*.whl" also matches ".whlx".
            var wheels = Directory.EnumerateFiles(privateDir)
                .Where(f => f.EndsWith(".whl", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => PyPath.Name(f).ToLowerInvariant(), PyText.Comparer);
            foreach (var wheel in wheels)
            {
                parts.Add(DefinitionParts.EncodePart($"privateLibraries/{PyPath.Name(wheel)}", File.ReadAllBytes(wheel)));
            }
        }

        return new JsonObject { ["parts"] = parts };
    }

    /// <summary>Write a definition response (nested paths kept) into a <c>*.UserDataFunction</c> folder; returns it.</summary>
    public static string UnpackDefinition(JsonObject definition, string destination)
    {
        var dest = DetectPath(destination);
        var decoded = DecodeParts(definition, "Definition response has no parts");
        Directory.CreateDirectory(dest);
        foreach (var (relative, payload) in decoded)
        {
            var normalized = NormalizePartPath(relative);
            if (Path.IsPathRooted(normalized) || normalized.Contains(':', StringComparison.Ordinal))
            {
                throw new UdfDefinitionException($"unsafe definition part path: {relative}");
            }

            var target = Path.Combine(dest, normalized.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, payload);
        }

        return dest;
    }

    /// <summary>True when the definition includes a <c>.platform</c> part.</summary>
    public static bool DefinitionHasPlatform(JsonObject definition) =>
        definition["parts"] is JsonArray parts
        && parts.Any(p => p is JsonObject o && o["path"] is JsonValue v && PyPath.Name(v.ToString()) == PlatformPart);

    /// <summary>Decode and parse the <c>definition.json</c> part.</summary>
    public static JsonObject DefinitionJson(JsonObject definition)
    {
        var raw = PartBytes(definition, DefinitionJsonAliases);
        JsonNode? data;
        try
        {
            data = JsonNode.Parse(PyText.DecodeUtf8Sig(raw));
        }
        catch (Exception exc) when (exc is JsonException or DecoderFallbackException)
        {
            throw new UdfDefinitionException($"Invalid definition.json content: {exc.Message}", exc);
        }

        return data as JsonObject ?? throw new UdfDefinitionException("definition.json must be a JSON object");
    }

    /// <summary>A copy of <paramref name="definition"/> with <c>definition.json</c> replaced (inserted first when absent).</summary>
    public static JsonObject ReplaceDefinitionJson(JsonObject definition, JsonObject definitionJson)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new UdfDefinitionException("Definition has no parts");
        }

        var raw = Encoding.UTF8.GetBytes(PyJson.Dumps(definitionJson, indent: 2));
        var newParts = new JsonArray();
        var replaced = false;
        foreach (var part in parts)
        {
            var path = part is JsonObject o && o["path"] is JsonValue v ? NormalizePartPath(v.ToString()) : null;
            if (path is not null && (DefinitionJsonAliases.Contains(path) || PyPath.Name(path) is "definition.json" or "definitions.json"))
            {
                newParts.Add(DefinitionParts.EncodePart(DefinitionJsonPart, raw));
                replaced = true;
            }
            else
            {
                newParts.Add(part?.DeepClone());
            }
        }

        if (!replaced)
        {
            newParts.Insert(0, DefinitionParts.EncodePart(DefinitionJsonPart, raw));
        }

        var copy = (JsonObject)definition.DeepClone();
        copy["parts"] = newParts;
        return copy;
    }

    /// <summary>A copy of <paramref name="definitionJson"/> with <c>connectedDataSources</c> cleared.</summary>
    public static JsonObject StripConnectedDataSources(JsonObject definitionJson)
    {
        var stripped = (JsonObject)definitionJson.DeepClone();
        stripped["connectedDataSources"] = new JsonArray();
        return stripped;
    }

    /// <summary>
    /// Copy <paramref name="remote"/>'s <c>connectedDataSources</c> (non-lists become empty) into a copy of
    /// <paramref name="source"/>; <c>Preserved</c> is whether the remote had the key at all.
    /// </summary>
    public static (JsonObject Merged, bool Preserved) MergeRemoteConnections(JsonObject source, JsonObject remote)
    {
        var merged = (JsonObject)source.DeepClone();
        if (!remote.TryGetPropertyValue("connectedDataSources", out var remoteSources))
        {
            return (merged, false);
        }

        merged["connectedDataSources"] = remoteSources is JsonArray list ? list.DeepClone() : new JsonArray();
        return (merged, true);
    }

    /// <summary>Normalized part path → decoded payload (last wins).</summary>
    public static Dictionary<string, byte[]> PartPayloads(JsonObject definition)
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, payload) in DecodeParts(definition, "Definition has no parts"))
        {
            payloads[NormalizePartPath(path)] = payload;
        }

        return payloads;
    }

    public static Dictionary<string, byte[]> FolderPayloads(string path) => PartPayloads(PackDefinition(path));

    public static string DefinitionToDiffText(JsonObject definition) => PayloadsToDiffText(PartPayloads(definition));

    public static string FolderToDiffText(string path) => PayloadsToDiffText(FolderPayloads(path));

    /// <summary><c>=== path ===</c> sections in code-point order; JSON / <c>.platform</c> pretty-sorted, wheels as <c>&lt;binary N bytes&gt;</c>.</summary>
    public static string PayloadsToDiffText(IReadOnlyDictionary<string, byte[]> payloads)
    {
        var sb = new StringBuilder();
        foreach (var name in payloads.Keys.Order(PyText.Comparer))
        {
            sb.Append("=== ").Append(name).Append(" ===\n").Append(NormalizePartText(name, payloads[name]));
        }

        return sb.ToString();
    }

    private static string NormalizePartText(string name, byte[] payload)
    {
        var lower = name.ToLowerInvariant();
        if (lower.EndsWith(".whl", StringComparison.Ordinal))
        {
            return $"<binary {payload.Length} bytes>\n";
        }

        string text;
        try
        {
            text = PartText.Decode(payload);
        }
        catch (DecoderFallbackException exc)
        {
            throw new UdfDefinitionException($"Invalid UTF-8 in part '{name}': {exc.Message}", exc);
        }

        if (lower.EndsWith(".json", StringComparison.Ordinal) || PyPath.Name(lower) == PlatformPart)
        {
            return PartText.PrettySortedJson(text) ?? PartText.WithNewline(text);
        }

        return PartText.WithNewline(text);
    }

    private static string? ResolveLocalFile(string folder, string[] candidates)
    {
        foreach (var relative in candidates)
        {
            var candidate = Path.Combine(folder, NormalizePartPath(relative).Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static byte[] PartBytes(JsonObject definition, string[] aliases)
    {
        var aliasPaths = aliases.Select(NormalizePartPath).ToHashSet(StringComparer.Ordinal);
        var aliasNames = aliasPaths.Select(PyPath.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (path, payload) in DecodeParts(definition, "Definition has no parts"))
        {
            var normalized = NormalizePartPath(path);
            if (aliasPaths.Contains(normalized) || aliasNames.Contains(PyPath.Name(normalized)))
            {
                return payload;
            }
        }

        throw new UdfDefinitionException($"Definition is missing part '{aliases[0]}'");
    }

    private static string NormalizePartPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    private static List<(string Path, byte[] Payload)> DecodeParts(JsonObject definition, string emptyMessage)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new UdfDefinitionException(emptyMessage);
        }

        try
        {
            return [.. parts.Select(DefinitionParts.DecodePart)];
        }
        catch (DefinitionPartsException exc)
        {
            throw new UdfDefinitionException(exc.Message, exc);
        }
    }
}
