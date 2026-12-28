using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Parsing;

namespace FabricTools.Kinds.OrgApp;

/// <summary>Invalid local Org App path or definition payload (Python <c>DefinitionError</c>).</summary>
public sealed class OrgAppDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Pack and unpack Fabric Org App definitions as Git-style folders (mirrors <c>org_app/definition.py</c>).</summary>
public static class OrgAppDefinition
{
    public const string DefinitionPart = "definition.json";
    public const string PlatformPart = ".platform";
    private static readonly string[] Suffixes = [".OrgApp", ".orgapp"];

    /// <summary>Bare stems gain <c>.OrgApp</c>; existing bare folders holding <c>definition.json</c> are kept.</summary>
    public static string DetectPath(string path) =>
        LocalPaths.EnsureKindPathSuffix(path, ".OrgApp", Suffixes, p => Directory.Exists(p) && File.Exists(Path.Combine(p, DefinitionPart)));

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

    /// <summary>Light check of a parsed <c>definition.json</c>: an object with list <c>elements</c> and optional string <c>$schema</c>.</summary>
    public static JsonObject ValidateDefinition(JsonNode? data, string label = DefinitionPart)
    {
        if (data is not JsonObject obj)
        {
            throw new OrgAppDefinitionException($"{label}: expected a JSON object");
        }

        if (obj["elements"] is not JsonArray)
        {
            throw new OrgAppDefinitionException($"{label}: missing list 'elements'");
        }

        if (obj["$schema"] is { } schema && !PyValue.IsStr(schema))
        {
            throw new OrgAppDefinitionException($"{label}: '$schema' must be a string when present");
        }

        return obj;
    }

    /// <summary>Read and validate a local <c>definition.json</c>.</summary>
    public static JsonObject LoadDefinition(string path)
    {
        if (!File.Exists(path))
        {
            throw new OrgAppDefinitionException($"Org App definition file not found: {path}");
        }

        string text;
        try
        {
            text = PyText.DecodeUtf8Sig(File.ReadAllBytes(path));
        }
        catch (IOException exc)
        {
            throw new OrgAppDefinitionException($"cannot read Org App definition {path}: {exc.Message}", exc);
        }

        JsonNode? data;
        try
        {
            data = JsonNode.Parse(text);
        }
        catch (JsonException exc)
        {
            throw new OrgAppDefinitionException($"invalid JSON in {path}: {exc.Message}", exc);
        }

        return ValidateDefinition(data, path);
    }

    /// <summary>Ensure <paramref name="path"/> is a packable Org App folder; returns the folder path.</summary>
    public static string ValidateLocal(string path)
    {
        var folder = DetectPath(path);
        if (!Directory.Exists(folder))
        {
            throw new OrgAppDefinitionException($"Org App folder not found: {folder}");
        }

        var definition = Path.Combine(folder, DefinitionPart);
        if (!File.Exists(definition))
        {
            throw new OrgAppDefinitionException($"Org App folder is missing '{DefinitionPart}': {folder}");
        }

        LoadDefinition(definition);
        return folder;
    }

    /// <summary>Definition: <c>definition.json</c>, then optional <c>.platform</c>.</summary>
    public static JsonObject PackDefinition(string path)
    {
        var folder = ValidateLocal(path);
        var parts = new JsonArray(DefinitionParts.EncodePart(DefinitionPart, File.ReadAllBytes(Path.Combine(folder, DefinitionPart))));
        var platform = Path.Combine(folder, PlatformPart);
        if (File.Exists(platform))
        {
            parts.Add(DefinitionParts.EncodePart(PlatformPart, File.ReadAllBytes(platform)));
        }

        return new JsonObject { ["parts"] = parts };
    }

    /// <summary>Write <c>definition.json</c> and <c>.platform</c> from a definition response (other parts ignored).</summary>
    public static string UnpackDefinition(JsonObject definition, string destination)
    {
        var payloads = PartPayloads(definition);
        if (!payloads.TryGetValue(DefinitionPart, out var definitionBytes))
        {
            throw new OrgAppDefinitionException($"Definition is missing required part: {DefinitionPart}");
        }

        ValidateDefinition(ParseRemote(definitionBytes, $"Invalid remote {DefinitionPart}"), $"remote {DefinitionPart}");
        Directory.CreateDirectory(destination);
        foreach (var (name, payload) in payloads)
        {
            if (name is DefinitionPart or PlatformPart)
            {
                File.WriteAllBytes(Path.Combine(destination, name), payload);
            }
        }

        return destination;
    }

    /// <summary>True when the definition includes a <c>.platform</c> part.</summary>
    public static bool DefinitionHasPlatform(JsonObject definition) =>
        definition["parts"] is JsonArray parts
        && parts.Any(p => p is JsonObject o && o["path"] is JsonValue v && PyPath.Name(v.ToString()) == PlatformPart);

    /// <summary>Decoded parts as <c>{file name: bytes}</c> (last wins).</summary>
    public static Dictionary<string, byte[]> PartPayloads(JsonObject definition)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new OrgAppDefinitionException("Definition response has no parts");
        }

        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            try
            {
                var (path, payload) = DefinitionParts.DecodePart(part);
                payloads[PyPath.Name(path)] = payload;
            }
            catch (DefinitionPartsException exc)
            {
                throw new OrgAppDefinitionException(exc.Message, exc);
            }
        }

        return payloads;
    }

    /// <summary>Pretty-sorted <c>definition.json</c> of a local folder.</summary>
    public static string FolderToDiffText(string path) =>
        NormalizeDefinition(File.ReadAllBytes(Path.Combine(ValidateLocal(path), DefinitionPart)));

    /// <summary>Pretty-sorted <c>definition.json</c> of a remote definition.</summary>
    public static string DefinitionToDiffText(JsonObject definition) =>
        PartPayloads(definition).TryGetValue(DefinitionPart, out var payload)
            ? NormalizeDefinition(payload)
            : throw new OrgAppDefinitionException($"Definition is missing required part: {DefinitionPart}");

    private static string NormalizeDefinition(byte[] payload)
    {
        var data = ValidateDefinition(ParseRemote(payload, $"Invalid {DefinitionPart}"));
        return PyJson.Dumps(data, indent: 2, sortKeys: true) + "\n";
    }

    private static JsonNode? ParseRemote(byte[] payload, string prefix)
    {
        try
        {
            return JsonNode.Parse(PyText.DecodeUtf8Sig(payload));
        }
        catch (Exception exc) when (exc is JsonException or DecoderFallbackException)
        {
            throw new OrgAppDefinitionException($"{prefix}: {exc.Message}", exc);
        }
    }
}
