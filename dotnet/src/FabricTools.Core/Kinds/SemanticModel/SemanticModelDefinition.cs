using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Parsing;

namespace FabricTools.Kinds.SemanticModel;

/// <summary>Invalid local semantic model path or definition payload (Python <c>DefinitionError</c>).</summary>
public sealed class SemanticModelDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Pack and unpack Fabric semantic model definitions as Git-style folders (mirrors <c>semantic_model/definition.py</c>).</summary>
public static class SemanticModelDefinition
{
    public const string PbismPart = "definition.pbism";
    public const string BimPart = "model.bim";
    public const string DefinitionDir = "definition";
    public const string PlatformPart = ".platform";
    public const string Tmdl = "TMDL";
    public const string Tmsl = "TMSL";
    private static readonly string[] Suffixes = [".SemanticModel", ".semanticmodel"];

    /// <summary>True when <paramref name="name"/> looks like a Fabric Git <c>*.SemanticModel</c> folder.</summary>
    public static bool IsFolderName(string name) => Suffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal));

    /// <summary>Bare stems gain <c>.SemanticModel</c>; existing bare folders holding <c>definition.pbism</c> are kept.</summary>
    public static string DetectPath(string path) =>
        LocalPaths.EnsureKindPathSuffix(path, ".SemanticModel", Suffixes, p => Directory.Exists(p) && File.Exists(Path.Combine(p, PbismPart)));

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

    /// <summary><c>TMDL</c> when <c>definition/</c> holds files, otherwise <c>TMSL</c> (validates first).</summary>
    public static string DetectFormat(string path) => HasTmdlFiles(ValidateLocal(path)) ? Tmdl : Tmsl;

    /// <summary>Ensure <paramref name="path"/> is a packable semantic model folder; returns the folder path.</summary>
    public static string ValidateLocal(string path)
    {
        var folder = DetectPath(path);
        if (!Directory.Exists(folder))
        {
            throw new SemanticModelDefinitionException($"Semantic model folder not found: {folder}");
        }

        var pbism = Path.Combine(folder, PbismPart);
        if (!File.Exists(pbism))
        {
            throw new SemanticModelDefinitionException($"Semantic model folder is missing '{PbismPart}': {folder}");
        }

        JsonNode? data;
        try
        {
            data = JsonNode.Parse(PyText.DecodeUtf8Sig(File.ReadAllBytes(pbism)));
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or DecoderFallbackException or JsonException)
        {
            throw new SemanticModelDefinitionException($"invalid {PbismPart} in {folder}: {exc.Message}", exc);
        }

        if (data is not JsonObject)
        {
            throw new SemanticModelDefinitionException($"{PbismPart} must be a JSON object: {folder}");
        }

        var hasTmdl = HasTmdlFiles(folder);
        var hasTmsl = File.Exists(Path.Combine(folder, BimPart));
        if (hasTmdl && hasTmsl)
        {
            throw new SemanticModelDefinitionException(
                $"semantic model folder has both '{DefinitionDir}/' and '{BimPart}' (use one format): {folder}");
        }

        if (!hasTmdl && !hasTmsl)
        {
            throw new SemanticModelDefinitionException(
                $"semantic model folder needs '{DefinitionDir}/' (TMDL) or '{BimPart}' (TMSL): {folder}");
        }

        return folder;
    }

    /// <summary>Fabric definition (all folder files, plus <c>format</c>) from a local folder.</summary>
    public static JsonObject PackDefinition(string path)
    {
        var folder = ValidateLocal(path);
        var format = HasTmdlFiles(folder) ? Tmdl : Tmsl;
        try
        {
            return DefinitionParts.PackDefinition(folder, format);
        }
        catch (DefinitionPartsException exc)
        {
            throw new SemanticModelDefinitionException(exc.Message, exc);
        }
    }

    /// <summary>Write a Fabric definition response to a local folder (all parts).</summary>
    public static string UnpackDefinition(JsonObject definition, string destination)
    {
        try
        {
            return DefinitionParts.UnpackDefinition(definition, destination);
        }
        catch (DefinitionPartsException exc)
        {
            throw new SemanticModelDefinitionException(exc.Message, exc);
        }
    }

    /// <summary>True when the definition includes a <c>.platform</c> part.</summary>
    public static bool DefinitionHasPlatform(JsonObject definition) =>
        definition["parts"] is JsonArray parts
        && parts.Any(p => p is JsonObject o && PyPath.Name(DefinitionParts.StringOf(o["path"]) ?? string.Empty) == PlatformPart);

    /// <summary>Decode definition parts to a <c>{relative_path: bytes}</c> map (forward slashes).</summary>
    public static Dictionary<string, byte[]> PartPayloads(JsonObject definition)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new SemanticModelDefinitionException("Definition response has no parts");
        }

        var output = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            try
            {
                var (path, payload) = DefinitionParts.DecodePart(part);
                output[path.Replace('\\', '/')] = payload;
            }
            catch (DefinitionPartsException exc)
            {
                throw new SemanticModelDefinitionException(exc.Message, exc);
            }
        }

        return output;
    }

    /// <summary>Every file under a validated local folder keyed by forward-slash relative path.</summary>
    public static Dictionary<string, byte[]> FolderPayloads(string path)
    {
        var folder = ValidateLocal(path);
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal);
    }

    public static string DefinitionToDiffText(JsonObject definition) => PayloadsToDiffText(PartPayloads(definition));

    public static string FolderToDiffText(string path) => PayloadsToDiffText(FolderPayloads(path));

    /// <summary>
    /// <c>=== path ===</c> sections in code-point path order; <c>.json</c> / <c>.pbism</c> / <c>.bim</c> pretty-printed with
    /// sorted keys when they parse, everything else newline-normalized text.
    /// </summary>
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
        string text;
        try
        {
            text = PartText.Decode(payload);
        }
        catch (DecoderFallbackException exc)
        {
            throw new SemanticModelDefinitionException($"Invalid UTF-8 in part '{name}': {exc.Message}", exc);
        }

        var lower = name.ToLowerInvariant();
        var json = lower.EndsWith(".json", StringComparison.Ordinal) || lower.EndsWith(".pbism", StringComparison.Ordinal)
            || lower.EndsWith(".bim", StringComparison.Ordinal);
        return (json ? PartText.PrettySortedJson(text) : null) ?? PartText.WithNewline(text);
    }

    private static bool HasTmdlFiles(string folder)
    {
        var definition = Path.Combine(folder, DefinitionDir);
        return Directory.Exists(definition) && Directory.EnumerateFiles(definition, "*", SearchOption.AllDirectories).Any();
    }
}
