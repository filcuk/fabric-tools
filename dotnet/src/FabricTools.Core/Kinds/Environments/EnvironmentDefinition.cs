using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Parsing;

namespace FabricTools.Kinds.Environments;

/// <summary>Invalid local Environment path or definition payload (Python <c>DefinitionError</c>).</summary>
public sealed class EnvironmentDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Pack and unpack Fabric Environment definitions as recursive Git-style folders (mirrors
/// <c>environment/definition.py</c>). The namespace is plural so it never shadows <see cref="System.Environment"/>.
/// </summary>
public static class EnvironmentDefinition
{
    public const string PlatformPart = ".platform";
    public const string SparkComputePart = "Setting/Sparkcompute.yml";
    private static readonly HashSet<string> TextSuffixes = new([".yml", ".yaml", ".py", ".json"], StringComparer.Ordinal);

    /// <summary>
    /// Any name ending in <c>.environment</c> (any case) is kept; bare stems gain <c>.Environment</c> unless the folder
    /// already looks like an unpacked Environment.
    /// </summary>
    public static string DetectPath(string path) =>
        PyPath.Name(path).EndsWith(".environment", StringComparison.OrdinalIgnoreCase)
            ? path
            : LocalPaths.EnsureKindPathSuffix(
                path,
                ".Environment",
                [".Environment", ".environment"],
                p => Directory.Exists(p)
                    && (File.Exists(Path.Combine(p, "Setting", "Sparkcompute.yml"))
                        || Directory.Exists(Path.Combine(p, "Libraries"))
                        || File.Exists(Path.Combine(p, PlatformPart))));

    /// <summary>Default Fabric display name from a local folder (strips a case-insensitive <c>.Environment</c>).</summary>
    public static string DisplayNameFromPath(string path)
    {
        var name = PyPath.Name(path);
        return name.EndsWith(".environment", StringComparison.OrdinalIgnoreCase) ? name[..^".Environment".Length] : name;
    }

    /// <summary>Ensure <paramref name="path"/> is a packable Environment folder with at least one known part.</summary>
    public static string ValidateLocal(string path)
    {
        var folder = DetectPath(path);
        if (!Directory.Exists(folder))
        {
            throw new EnvironmentDefinitionException($"Environment folder not found: {folder}");
        }

        var known = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Any(f => IsKnownContent(Path.GetRelativePath(folder, f).Replace('\\', '/')));
        if (!known)
        {
            throw new EnvironmentDefinitionException(
                "Environment folder has no definition content; expected at least one file "
                + $"under Libraries/, {SparkComputePart}, or {PlatformPart}: {folder}");
        }

        return folder;
    }

    /// <summary>Definition with every file under the folder as a part.</summary>
    public static JsonObject PackDefinition(string path)
    {
        var folder = ValidateLocal(path);
        try
        {
            return new JsonObject { ["parts"] = new JsonArray([.. DefinitionParts.PackFolder(folder)]) };
        }
        catch (DefinitionPartsException exc)
        {
            throw new EnvironmentDefinitionException(exc.Message, exc);
        }
    }

    /// <summary>Write a definition response under <paramref name="destination"/>; requires one recognized part.</summary>
    public static string UnpackDefinition(JsonObject definition, string destination)
    {
        var parts = Parts(definition);
        try
        {
            if (!parts.Select(DefinitionParts.DecodePart).Any(p => IsKnownContent(p.Path)))
            {
                throw new EnvironmentDefinitionException("Definition has no recognized Environment parts");
            }

            return DefinitionParts.UnpackParts([.. parts], destination);
        }
        catch (DefinitionPartsException exc)
        {
            throw new EnvironmentDefinitionException(exc.Message, exc);
        }
    }

    /// <summary>True when the definition includes a top-level <c>.platform</c> part.</summary>
    public static bool DefinitionHasPlatform(JsonObject definition) =>
        definition["parts"] is JsonArray parts
        && parts.Any(p => p is JsonObject o && o["path"] is JsonValue v && v.ToString().Replace('\\', '/') == PlatformPart);

    public static string FolderToDiffText(string path) => PartsToDiffText(Parts(PackDefinition(path)));

    public static string DefinitionToDiffText(JsonObject definition) => PartsToDiffText(Parts(definition));

    /// <summary>
    /// <c>--- path</c> sections ordered by lower-cased path, <c>.platform</c> excluded; text parts newline-normalized
    /// (JSON pretty-sorted), others and non-UTF-8 text as <c>&lt;binary N bytes&gt;</c>.
    /// </summary>
    public static string PartsToDiffText(IEnumerable<JsonNode?> parts)
    {
        List<(string Path, byte[] Payload)> decoded;
        try
        {
            decoded = [.. parts.Select(DefinitionParts.DecodePart)];
        }
        catch (DefinitionPartsException exc)
        {
            throw new EnvironmentDefinitionException(exc.Message, exc);
        }

        var sb = new StringBuilder();
        foreach (var (path, payload) in decoded.Where(p => p.Path != PlatformPart).OrderBy(p => p.Path.ToLowerInvariant(), PyText.Comparer))
        {
            sb.Append("--- ").Append(path).Append('\n').Append(RenderPayload(path, payload));
        }

        return sb.ToString();
    }

    private static string RenderPayload(string path, byte[] payload)
    {
        var suffix = PyPath.Suffix(path).ToLowerInvariant();
        if (!TextSuffixes.Contains(suffix))
        {
            return $"<binary {payload.Length} bytes>\n";
        }

        string text;
        try
        {
            text = PartText.Decode(payload);
        }
        catch (DecoderFallbackException)
        {
            return $"<binary {payload.Length} bytes>\n";
        }

        if (suffix == ".json")
        {
            try
            {
                text = PyJson.Dumps(JsonNode.Parse(text), indent: 2, sortKeys: true);
            }
            catch (JsonException)
            {
            }
        }

        return text.TrimEnd('\n') + "\n";
    }

    private static List<JsonNode?> Parts(JsonObject definition) =>
        definition["parts"] is JsonArray { Count: > 0 } parts
            ? [.. parts]
            : throw new EnvironmentDefinitionException("Definition response has no parts");

    private static bool IsKnownContent(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized is PlatformPart or SparkComputePart || normalized.StartsWith("Libraries/", StringComparison.Ordinal);
    }
}
