using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FabricTools.Compat;

namespace FabricTools.Definitions;

/// <summary>Invalid local folder or definition parts payload.</summary>
public sealed class DefinitionPartsException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Pack and unpack Fabric item definition parts (InlineBase64 folder trees).</summary>
public static partial class DefinitionParts
{
    public const string PayloadType = "InlineBase64";

    [GeneratedRegex("^[A-Za-z]:/")]
    private static partial Regex DriveRootRegex();

    [GeneratedRegex("[^A-Za-z0-9+/=]")]
    private static partial Regex NonBase64Regex();

    /// <summary>Build one Fabric definition part from a relative forward-slash path and raw bytes.</summary>
    public static JsonObject EncodePart(string path, byte[] payload)
    {
        if (path.Length == 0 || path.StartsWith('/') || path.Contains('\\', StringComparison.Ordinal))
        {
            throw new DefinitionPartsException(
                $"invalid definition part path {PyRepr.Str(path)}: use relative forward-slash paths");
        }

        if (DriveRootRegex().IsMatch(path) || HasParentSegment(path))
        {
            throw new DefinitionPartsException($"unsafe definition part path: {path}");
        }

        return new JsonObject
        {
            ["path"] = path,
            ["payload"] = Convert.ToBase64String(payload),
            ["payloadType"] = PayloadType,
        };
    }

    /// <summary>Decode one definition part to its relative path and bytes.</summary>
    public static (string Path, byte[] Payload) DecodePart(JsonNode? part)
    {
        if (part is not JsonObject obj)
        {
            throw new DefinitionPartsException("Definition part must be an object");
        }

        if (StringOf(obj["path"]) is not { Length: > 0 } path)
        {
            throw new DefinitionPartsException("Definition part is missing path");
        }

        if (StringOf(obj["payload"]) is not { } payload)
        {
            throw new DefinitionPartsException($"Definition part '{path}' is missing payload");
        }

        var payloadType = obj.TryGetPropertyValue("payloadType", out var typeNode) ? PyText(typeNode) : PayloadType;
        if (payloadType != PayloadType)
        {
            throw new DefinitionPartsException(
                $"Unsupported payloadType '{payloadType}' for part '{path}' (expected {PayloadType})");
        }

        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || HasParentSegment(normalized))
        {
            throw new DefinitionPartsException($"unsafe definition part path: {path}");
        }

        try
        {
            // Python b64decode(validate=False) discards characters outside the alphabet.
            return (normalized, Convert.FromBase64String(NonBase64Regex().Replace(payload, string.Empty)));
        }
        catch (FormatException exc)
        {
            throw new DefinitionPartsException($"Invalid base64 payload for part '{path}'", exc);
        }
    }

    /// <summary>
    /// Recursively pack all files under <paramref name="root"/> (relative forward-slash paths,
    /// sorted case-insensitively; empty directories are omitted).
    /// </summary>
    public static List<JsonObject> PackFolder(string root)
    {
        if (!Directory.Exists(root))
        {
            throw new DefinitionPartsException($"definition folder not found: {PyPath.Normalize(root)}");
        }

        // The SearchOption overload includes hidden files (.platform) unlike EnumerationOptions defaults.
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => (Full: f, Relative: Path.GetRelativePath(root, f).Replace('\\', '/')))
            .OrderBy(f => f.Relative.ToLowerInvariant(), StringComparer.Ordinal)
            .ToList();
        var parts = files.Select(f => EncodePart(f.Relative, File.ReadAllBytes(f.Full))).ToList();
        if (parts.Count == 0)
        {
            throw new DefinitionPartsException($"definition folder has no files: {PyPath.Normalize(root)}");
        }

        return parts;
    }

    /// <summary>Write decoded parts under <paramref name="destination"/>; returns the folder.</summary>
    public static string UnpackParts(IReadOnlyList<JsonNode?> parts, string destination)
    {
        if (parts.Count == 0)
        {
            throw new DefinitionPartsException("Definition has no parts");
        }

        Directory.CreateDirectory(destination);
        var destFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var part in parts)
        {
            var (relative, payload) = DecodePart(part);
            var target = Path.GetFullPath(Path.Combine(destFull, relative));
            if (!target.StartsWith(destFull + Path.DirectorySeparatorChar, comparison))
            {
                throw new DefinitionPartsException($"definition part escapes destination: {relative}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, payload);
        }

        return destination;
    }

    /// <summary>The <c>parts</c> list of a Fabric definition response object.</summary>
    public static JsonArray PartsFromDefinition(JsonObject definition)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new DefinitionPartsException("Definition response has no parts");
        }

        return parts;
    }

    /// <summary>Unpack a Fabric <c>{parts: [...]}</c> definition object to a local folder.</summary>
    public static string UnpackDefinition(JsonObject definition, string destination) =>
        UnpackParts([.. PartsFromDefinition(definition)], destination);

    /// <summary>Fabric definition object from a local folder; <paramref name="format"/> (e.g. TMDL, PBIR) when set.</summary>
    public static JsonObject PackDefinition(string root, string? format = null)
    {
        var definition = new JsonObject { ["parts"] = new JsonArray([.. PackFolder(root)]) };
        if (format is not null)
        {
            definition["format"] = format;
        }

        return definition;
    }

    private static bool HasParentSegment(string path) => path.Split('/', '\\').Contains("..");

    internal static string? StringOf(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>Python <c>str(value)</c> for a JSON scalar (for messages).</summary>
    private static string PyText(JsonNode? node) => node switch
    {
        null => "None",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue v when v.GetValueKind() == JsonValueKind.True => "True",
        JsonValue v when v.GetValueKind() == JsonValueKind.False => "False",
        _ => node.ToJsonString(),
    };
}
