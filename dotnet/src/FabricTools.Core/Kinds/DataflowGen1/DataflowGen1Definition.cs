using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.DataflowGen1;

/// <summary>Invalid local or remote Dataflow Gen1 <c>model.json</c>.</summary>
public sealed class DataflowGen1DefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Load, validate and prepare CDM <c>model.json</c> files (mirrors <c>dataflow_gen1/definition.py</c>).</summary>
public static class DataflowGen1Definition
{
    public const string Extension = ".json";
    public const string DefaultName = "Dataflow";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Append <c>.json</c> unless <paramref name="path"/> already has it (any case).</summary>
    public static string EnsureModelPath(string path) =>
        PyPath.Suffix(path).Equals(Extension, StringComparison.OrdinalIgnoreCase)
            ? PyPath.Normalize(path)
            : LocalPaths.EnsureKindPathSuffix(path, Extension);

    /// <summary>Read and validate a local model.</summary>
    public static JsonObject LoadModel(string path)
    {
        path = EnsureModelPath(path);
        if (!File.Exists(path))
        {
            throw new DataflowGen1DefinitionException($"model file not found: {path}");
        }

        string text;
        try
        {
            text = PyText.DecodeUtf8Sig(File.ReadAllBytes(path));
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new DataflowGen1DefinitionException($"cannot read model file {path}: {exc.Message}", exc);
        }

        JsonNode? data;
        try
        {
            data = JsonNode.Parse(text);
        }
        catch (JsonException exc)
        {
            throw new DataflowGen1DefinitionException($"invalid JSON in {path}: {exc.Message}", exc);
        }

        return ValidateModel(data, path);
    }

    /// <summary>Require an object with a non-empty <c>name</c>, and a list <c>entities</c> when present.</summary>
    public static JsonObject ValidateModel(JsonNode? data, string label = "model")
    {
        if (data is not JsonObject model)
        {
            throw new DataflowGen1DefinitionException($"{label}: expected a JSON object");
        }

        if (ModelName(model) is null)
        {
            throw new DataflowGen1DefinitionException($"{label}: missing non-empty string 'name'");
        }

        return model["entities"] is null or JsonArray
            ? model
            : throw new DataflowGen1DefinitionException($"{label}: 'entities' must be a list when present");
    }

    /// <summary>Trimmed <c>name</c> (<c>Dataflow</c> when missing).</summary>
    public static string DisplayNameFromModel(JsonObject model) => ModelName(model) ?? DefaultName;

    /// <summary>Write pretty JSON (creates parent folders); returns the path.</summary>
    public static string WriteModel(JsonObject model, string path)
    {
        path = EnsureModelPath(path);
        if (Path.GetDirectoryName(path) is { Length: > 0 } parent)
        {
            Directory.CreateDirectory(parent);
        }

        // Python text mode writes platform newlines.
        File.WriteAllText(path, (PyJson.Dumps(model) + "\n").Replace("\n", System.Environment.NewLine, StringComparison.Ordinal), Utf8NoBom);
        return path;
    }

    /// <summary>Copy without model and entity <c>partitions</c> (Power BI rejects them on import).</summary>
    public static JsonObject StripPartitions(JsonObject model)
    {
        var cleaned = model.DeepClone().AsObject();
        foreach (var entity in (cleaned["entities"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            entity.Remove("partitions");
        }

        cleaned.Remove("partitions");
        return cleaned;
    }

    /// <summary>Strip partitions and, when <paramref name="displayName"/> is given, rename.</summary>
    public static JsonObject PrepareForImport(JsonObject model, string? displayName = null)
    {
        var prepared = StripPartitions(model);
        if (displayName is not null)
        {
            var name = displayName.Trim();
            if (name.Length == 0)
            {
                throw new DataflowGen1DefinitionException("display name must be non-empty");
            }

            prepared["name"] = name;
        }

        return ValidateModel(prepared, "import model");
    }

    /// <summary>Minified UTF-8 JSON for the import upload.</summary>
    public static byte[] ToBytes(JsonObject model) => Utf8NoBom.GetBytes(PyJson.DumpsMinified(model));

    /// <summary>Pretty JSON with sorted keys and no partitions.</summary>
    public static string ToDiffText(JsonObject model) => PyJson.Dumps(StripPartitions(model), sortKeys: true) + "\n";

    private static string? ModelName(JsonObject model) => ItemNames.StringOf(model["name"])?.Trim() is { Length: > 0 } name ? name : null;
}
