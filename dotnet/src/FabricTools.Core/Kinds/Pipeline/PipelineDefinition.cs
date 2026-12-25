using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Parsing;

namespace FabricTools.Kinds.Pipeline;

/// <summary>Invalid local pipeline path or definition payload (Python <c>DefinitionError</c>).</summary>
public sealed class PipelineDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Pack and unpack Fabric DataPipeline definitions as Git-style folders (mirrors <c>pipeline/definition.py</c>).</summary>
public static class PipelineDefinition
{
    public const string ContentPart = "pipeline-content.json";
    public const string PlatformPart = ".platform";
    public const string SchedulesPart = ".schedules";
    private static readonly string[] Suffixes = [".DataPipeline", ".datapipeline"];

    /// <summary>Bare stems gain <c>.DataPipeline</c>; existing bare folders holding <c>pipeline-content.json</c> are kept.</summary>
    public static string DetectPath(string path) =>
        LocalPaths.EnsureKindPathSuffix(
            path, ".DataPipeline", Suffixes, p => Directory.Exists(p) && File.Exists(Path.Combine(p, ContentPart)));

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

    /// <summary>Light structural check of a parsed <c>pipeline-content.json</c>.</summary>
    public static JsonObject ValidateContent(JsonNode? data, string label = ContentPart)
    {
        if (data is not JsonObject obj)
        {
            throw new PipelineDefinitionException($"{label}: expected a JSON object");
        }

        if (obj["properties"] is not JsonObject)
        {
            throw new PipelineDefinitionException($"{label}: missing object 'properties'");
        }

        return obj;
    }

    /// <summary>Read and validate a local <c>pipeline-content.json</c>.</summary>
    public static JsonObject LoadContent(string path)
    {
        if (!File.Exists(path))
        {
            throw new PipelineDefinitionException($"pipeline content file not found: {path}");
        }

        string text;
        try
        {
            text = PyText.DecodeUtf8Sig(File.ReadAllBytes(path));
        }
        catch (IOException exc)
        {
            throw new PipelineDefinitionException($"cannot read pipeline content {path}: {exc.Message}", exc);
        }

        JsonNode? data;
        try
        {
            data = JsonNode.Parse(text);
        }
        catch (JsonException exc)
        {
            throw new PipelineDefinitionException($"invalid JSON in {path}: {exc.Message}", exc);
        }

        return ValidateContent(data, path);
    }

    /// <summary>Ensure <paramref name="path"/> is a packable DataPipeline folder; returns the folder path.</summary>
    public static string ValidateLocal(string path)
    {
        var folder = DetectPath(path);
        if (!Directory.Exists(folder))
        {
            throw new PipelineDefinitionException($"DataPipeline folder not found: {folder}");
        }

        var content = Path.Combine(folder, ContentPart);
        if (!File.Exists(content))
        {
            throw new PipelineDefinitionException($"DataPipeline folder is missing '{ContentPart}': {folder}");
        }

        LoadContent(content);
        return folder;
    }

    /// <summary>Definition from a local folder; <c>.schedules</c> only with <paramref name="includeSchedules"/>.</summary>
    public static JsonObject PackDefinition(string path, bool includeSchedules = false)
    {
        var parts = new JsonArray();
        foreach (var (name, payload) in FolderPayloadList(ValidateLocal(path), includeSchedules))
        {
            parts.Add(DefinitionParts.EncodePart(name, payload));
        }

        return new JsonObject { ["parts"] = parts };
    }

    /// <summary>
    /// Write a definition response into <paramref name="destination"/>. Without <paramref name="includeSchedules"/>,
    /// skips <c>.schedules</c> and removes a leftover local one.
    /// </summary>
    public static string UnpackDefinition(JsonObject definition, string destination, bool includeSchedules = false)
    {
        var decoded = DecodeParts(definition);
        var byName = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (relative, payload) in decoded)
        {
            byName[PyPath.Name(relative)] = payload;
        }

        if (!byName.TryGetValue(ContentPart, out var contentBytes))
        {
            throw new PipelineDefinitionException($"Definition is missing required part(s): {ContentPart}");
        }

        JsonNode? content;
        try
        {
            content = JsonNode.Parse(PyText.DecodeUtf8Sig(contentBytes));
        }
        catch (Exception exc) when (exc is JsonException or DecoderFallbackException)
        {
            throw new PipelineDefinitionException($"Invalid remote {ContentPart}: {exc.Message}", exc);
        }

        ValidateContent(content, $"remote {ContentPart}");
        Directory.CreateDirectory(destination);
        foreach (var (relative, payload) in decoded)
        {
            var name = PyPath.Name(relative);
            if (!includeSchedules && name == SchedulesPart)
            {
                continue;
            }

            File.WriteAllBytes(Path.Combine(destination, name), payload);
        }

        if (!includeSchedules)
        {
            var leftover = Path.Combine(destination, SchedulesPart);
            if (File.Exists(leftover))
            {
                File.Delete(leftover);
            }
        }

        return destination;
    }

    /// <summary><paramref name="definition"/> without <c>.schedules</c> parts (a copy only when something was removed).</summary>
    public static JsonObject WithoutSchedules(JsonObject definition)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            return definition;
        }

        var kept = parts.Where(p => !IsSchedules(p)).ToList();
        if (kept.Count == parts.Count)
        {
            return definition;
        }

        var copy = (JsonObject)definition.DeepClone();
        copy["parts"] = new JsonArray([.. kept.Select(p => p?.DeepClone())]);
        return copy;
    }

    /// <summary>Deep copies of the <c>.schedules</c> parts in <paramref name="definition"/>.</summary>
    public static List<JsonNode> SchedulesParts(JsonObject definition) =>
        definition["parts"] is JsonArray parts ? [.. parts.Where(IsSchedules).Select(p => p!.DeepClone())] : [];

    /// <summary>
    /// Strip schedules from <paramref name="definition"/>, then attach those of <paramref name="remote"/> (pipeline-only
    /// overwrite). Returns the merged definition and whether any remote schedules were preserved.
    /// </summary>
    public static (JsonObject Definition, bool Preserved) WithRemoteSchedules(JsonObject definition, JsonObject remote)
    {
        var baseDefinition = WithoutSchedules(definition);
        var schedules = SchedulesParts(remote);
        if (schedules.Count == 0)
        {
            return (baseDefinition, false);
        }

        var merged = (JsonObject)baseDefinition.DeepClone();
        var parts = merged["parts"] as JsonArray ?? [];
        foreach (var part in schedules)
        {
            parts.Add(part);
        }

        merged["parts"] = parts;
        return (merged, true);
    }

    /// <summary>True when the definition includes a <c>.platform</c> part.</summary>
    public static bool DefinitionHasPlatform(JsonObject definition) =>
        definition["parts"] is JsonArray parts && parts.Any(p => PartName(p) == PlatformPart);

    /// <summary>Decoded parts as <c>{file name: bytes}</c> (last wins).</summary>
    public static Dictionary<string, byte[]> PartPayloads(JsonObject definition, bool includeSchedules = false)
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (relative, payload) in DecodeParts(definition))
        {
            var name = PyPath.Name(relative);
            if (includeSchedules || name != SchedulesPart)
            {
                payloads[name] = payload;
            }
        }

        return payloads;
    }

    /// <summary>Packable local parts as <c>{file name: bytes}</c>.</summary>
    public static Dictionary<string, byte[]> FolderPayloads(string path, bool includeSchedules = false) =>
        FolderPayloadList(ValidateLocal(path), includeSchedules).ToDictionary(p => p.Name, p => p.Payload, StringComparer.Ordinal);

    public static string DefinitionToDiffText(JsonObject definition, bool includeSchedules = false) =>
        PayloadsToDiffText(PartPayloads(definition, includeSchedules: true), includeSchedules);

    public static string FolderToDiffText(string path, bool includeSchedules = false) =>
        PayloadsToDiffText(FolderPayloads(path, includeSchedules: true), includeSchedules);

    /// <summary>
    /// Deterministic multi-section text of the compare whitelist: <c>pipeline-content.json</c>, then <c>.schedules</c> with
    /// <paramref name="includeSchedules"/>; <c>.platform</c> is always excluded.
    /// </summary>
    public static string PayloadsToDiffText(IReadOnlyDictionary<string, byte[]> payloads, bool includeSchedules = false)
    {
        var sb = new StringBuilder();
        string[] names = includeSchedules ? [ContentPart, SchedulesPart] : [ContentPart];
        foreach (var name in names)
        {
            if (payloads.TryGetValue(name, out var payload))
            {
                string text;
                try
                {
                    text = PartText.Decode(payload);
                }
                catch (DecoderFallbackException exc)
                {
                    throw new PipelineDefinitionException($"Invalid UTF-8 in part '{name}': {exc.Message}", exc);
                }

                sb.Append("=== ").Append(name).Append(" ===\n").Append(PartText.PrettySortedJson(text) ?? PartText.WithNewline(text));
            }
        }

        return sb.ToString();
    }

    private static string PartName(JsonNode? part) =>
        part is JsonObject o && o["path"] is JsonValue v ? PyPath.Name(v.ToString()) : string.Empty;

    private static bool IsSchedules(JsonNode? part) => part is JsonObject && PartName(part) == SchedulesPart;

    private static List<(string Name, byte[] Payload)> FolderPayloadList(string folder, bool includeSchedules)
    {
        var list = new List<(string, byte[])> { (ContentPart, File.ReadAllBytes(Path.Combine(folder, ContentPart))) };
        string[] optional = includeSchedules ? [PlatformPart, SchedulesPart] : [PlatformPart];
        foreach (var name in optional)
        {
            var file = Path.Combine(folder, name);
            if (File.Exists(file))
            {
                list.Add((name, File.ReadAllBytes(file)));
            }
        }

        return list;
    }

    private static List<(string Path, byte[] Payload)> DecodeParts(JsonObject definition)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new PipelineDefinitionException("Definition response has no parts");
        }

        try
        {
            return [.. parts.Select(DefinitionParts.DecodePart)];
        }
        catch (DefinitionPartsException exc)
        {
            throw new PipelineDefinitionException(exc.Message, exc);
        }
    }
}
