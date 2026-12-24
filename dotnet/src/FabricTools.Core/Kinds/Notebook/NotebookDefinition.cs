using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Parsing;

namespace FabricTools.Kinds.Notebook;

/// <summary>Invalid local notebook path or definition payload (Python <c>notebook.definition.DefinitionError</c>).</summary>
public sealed class NotebookDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Fabric notebook definition format.</summary>
public enum NotebookFormat
{
    Ipynb,
    FabricGit,
}

/// <summary>Pack and unpack Fabric notebook public definitions (mirrors <c>notebook/definition.py</c>).</summary>
public static class NotebookDefinition
{
    public static readonly IReadOnlyList<string> FabricGitContentNames =
        ["notebook-content.py", "notebook-content.sql", "notebook-content.scala", "notebook-content.r"];

    public const string IpynbPartPath = "artifact.content.ipynb";
    public const string PlatformPartPath = ".platform";
    public const string PayloadType = "InlineBase64";

    /// <summary>Fabric stores default lakehouse / environment under <c>metadata.dependencies</c>.</summary>
    public static readonly IReadOnlyList<string> PreserveDependencyKeys = ["lakehouse", "environment"];

    private static readonly string[] OptionalCompanions = ["notebook-settings.json", "fs-settings.json"];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>API value for a format (<c>ipynb</c> / <c>fabricGitSource</c>).</summary>
    public static string FormatForApi(NotebookFormat format) => format == NotebookFormat.Ipynb ? "ipynb" : "fabricGitSource";

    private static bool IsNotebookFolderName(string name) =>
        name.EndsWith(".Notebook", StringComparison.Ordinal) || name.EndsWith(".notebook", StringComparison.Ordinal);

    /// <summary>
    /// Append <c>.ipynb</c> unless the path is already a <c>.ipynb</c> file or a
    /// <c>*.Notebook</c> / <c>*.notebook</c> folder (bare stems like <c>ETL</c> become <c>ETL.ipynb</c>).
    /// </summary>
    public static string EnsureNotebookPath(string path)
    {
        var p = PyPath.Normalize(path);
        if (string.Equals(PyPath.Suffix(p), ".ipynb", StringComparison.OrdinalIgnoreCase) || IsNotebookFolderName(PyPath.Name(p)))
        {
            return p;
        }

        return LocalPaths.EnsureKindPathSuffix(p, ".ipynb", [".ipynb", ".Notebook", ".notebook"]);
    }

    /// <summary>Infer the definition format from a local file or <c>.Notebook</c> folder path.</summary>
    public static NotebookFormat DetectFormat(string path)
    {
        var p = EnsureNotebookPath(path);
        if (IsNotebookFolderName(PyPath.Name(p)))
        {
            return NotebookFormat.FabricGit;
        }

        if (string.Equals(PyPath.Suffix(p), ".ipynb", StringComparison.OrdinalIgnoreCase))
        {
            return NotebookFormat.Ipynb;
        }

        throw new NotebookDefinitionException(
            $"Unsupported notebook path '{p}'. Expected a .ipynb file or a *.Notebook folder.");
    }

    /// <summary>Default Fabric display name from a local path stem.</summary>
    public static string DisplayNameFromPath(string path)
    {
        var name = PyPath.Name(path);
        if (IsNotebookFolderName(name))
        {
            return name[..^".Notebook".Length];
        }

        var suffix = PyPath.Suffix(name);
        return name[..^suffix.Length];
    }

    /// <summary>Ensure the path exists and looks like a packable notebook; returns its format.</summary>
    public static NotebookFormat ValidateLocalNotebook(string path)
    {
        var p = EnsureNotebookPath(path);
        var format = DetectFormat(p);
        if (format == NotebookFormat.Ipynb)
        {
            if (!File.Exists(p))
            {
                throw new NotebookDefinitionException($"Notebook file not found: {p}");
            }

            ReadIpynb(p); // validate JSON shape
            return format;
        }

        if (!Directory.Exists(p))
        {
            throw new NotebookDefinitionException($"Notebook folder not found: {p}");
        }

        var content = FindFabricGitContent(p);
        if (!File.Exists(Path.Combine(p, PlatformPartPath)))
        {
            throw new NotebookDefinitionException($"Fabric Git notebook folder is missing '{PlatformPartPath}': {p}");
        }

        if (content is null)
        {
            throw new NotebookDefinitionException(
                $"Fabric Git notebook folder is missing a content file ({string.Join(", ", FabricGitContentNames)}): {p}");
        }

        return format;
    }

    /// <summary>
    /// nbformat normalisation: a deep copy with missing cell <c>id</c>s added (nbformat ≥ 4.5)
    /// and duplicate ids repaired, using nbformat's 8-hex corpus ids.
    /// </summary>
    public static JsonObject NormalizeIpynb(JsonObject notebook)
    {
        if (!notebook.ContainsKey("cells"))
        {
            throw new NotebookDefinitionException("Invalid notebook object: missing cells");
        }

        if (notebook["cells"] is not JsonArray)
        {
            throw new NotebookDefinitionException("Invalid notebook object: cells must be a list");
        }

        var normalized = (JsonObject)notebook.DeepClone();
        var cells = normalized["cells"]!.AsArray();

        // fabric_tools pre-step: int(x or default), (4, 0) when not coercible.
        var (major, minor) = (PyIntOr(normalized["nbformat"], 4), PyIntOr(normalized["nbformat_minor"], 0));
        if (major is null || minor is null)
        {
            (major, minor) = (4, 0);
        }

        if (AtLeast45(major.Value, minor.Value))
        {
            foreach (var cell in cells.OfType<JsonObject>())
            {
                if (!cell.ContainsKey("id"))
                {
                    cell["id"] = GenerateCorpusId();
                }
            }
        }

        // nbformat.validator.normalize: raw nb.get("nbformat", 1) / nb.get("nbformat_minor", 0).
        var rawMajor = normalized.ContainsKey("nbformat") ? NumberOf(normalized["nbformat"]) : 1;
        var rawMinor = normalized.ContainsKey("nbformat_minor") ? NumberOf(normalized["nbformat_minor"]) : 0;
        if (rawMajor is { } rm && rawMinor is { } rn && AtLeast45(rm, rn))
        {
            foreach (var cell in cells.OfType<JsonObject>())
            {
                if (!cell.ContainsKey("id"))
                {
                    cell["id"] = GenerateCorpusId();
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cell in cells.OfType<JsonObject>())
            {
                if (!cell.ContainsKey("id"))
                {
                    continue;
                }

                var key = cell["id"]?.ToJsonString() ?? "null";
                if (seen.Contains(key))
                {
                    cell["id"] = GenerateCorpusId();
                }

                seen.Add(key);
            }
        }

        return normalized;
    }

    /// <summary>Build a Fabric notebook definition object from a local path.</summary>
    public static JsonObject PackDefinition(string path)
    {
        var p = PyPath.Normalize(path);
        var format = ValidateLocalNotebook(p);
        if (format == NotebookFormat.Ipynb)
        {
            return PackIpynbObject(ReadIpynb(p));
        }

        var content = FindFabricGitContent(p)!;
        var parts = new JsonArray
        {
            Part(PyPath.Name(content), File.ReadAllBytes(content)),
            Part(PlatformPartPath, File.ReadAllBytes(Path.Combine(p, PlatformPartPath))),
        };
        foreach (var optional in OptionalCompanions)
        {
            var file = Path.Combine(p, optional);
            if (File.Exists(file))
            {
                parts.Add(Part(optional, File.ReadAllBytes(file)));
            }
        }

        return new JsonObject { ["format"] = FormatForApi(format), ["parts"] = parts };
    }

    /// <summary>ipynb-format Fabric definition from raw <c>.ipynb</c> bytes.</summary>
    public static JsonObject PackIpynbBytes(byte[] raw) =>
        new() { ["format"] = FormatForApi(NotebookFormat.Ipynb), ["parts"] = new JsonArray(Part(IpynbPartPath, raw)) };

    /// <summary>ipynb-format Fabric definition from a notebook object (normalized, Python <c>json.dumps</c> bytes).</summary>
    public static JsonObject PackIpynbObject(JsonObject notebook) =>
        PackIpynbBytes(StrictUtf8.GetBytes(PyJson.DumpsCompact(NormalizeIpynb(notebook))));

    /// <summary>Load, validate and normalize a local <c>.ipynb</c> file.</summary>
    public static JsonObject ReadIpynb(string path)
    {
        var shown = PyPath.Normalize(path);
        JsonNode? data;
        try
        {
            data = JsonNode.Parse(DecodeUtf8Sig(File.ReadAllBytes(path)));
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException)
        {
            throw new NotebookDefinitionException($"Invalid .ipynb file '{shown}': {exc.Message}", exc);
        }

        if (data is not JsonObject obj || !obj.ContainsKey("cells"))
        {
            throw new NotebookDefinitionException($"Invalid .ipynb file '{shown}': missing cells");
        }

        try
        {
            return NormalizeIpynb(obj);
        }
        catch (NotebookDefinitionException exc)
        {
            throw new NotebookDefinitionException($"Invalid .ipynb file '{shown}': {exc.Message}", exc);
        }
    }

    /// <summary>Copy of <paramref name="notebook"/> without lakehouse/environment dependency keys.</summary>
    public static JsonObject StripPreservedDependencies(JsonObject notebook)
    {
        var stripped = (JsonObject)notebook.DeepClone();
        if (stripped["metadata"] is not JsonObject meta || meta["dependencies"] is not JsonObject deps)
        {
            return stripped;
        }

        foreach (var key in PreserveDependencyKeys)
        {
            deps.Remove(key);
        }

        if (deps.Count == 0)
        {
            meta.Remove("dependencies");
        }

        return stripped;
    }

    /// <summary>
    /// Copy remote <c>metadata.dependencies.lakehouse</c> / <c>environment</c> into
    /// <paramref name="local"/> where the local notebook omits the key (explicit local values,
    /// including <c>{}</c>, win). Returns the merged copy and the keys filled from remote.
    /// </summary>
    public static (JsonObject Merged, List<string> Preserved) MergeRemoteDependencies(JsonObject local, JsonObject remote)
    {
        var merged = (JsonObject)local.DeepClone();
        if (remote["metadata"] is not JsonObject remoteMeta || remoteMeta["dependencies"] is not JsonObject { Count: > 0 } remoteDeps)
        {
            return (merged, []);
        }

        if (merged["metadata"] is not JsonObject localMeta)
        {
            localMeta = [];
            merged["metadata"] = localMeta;
        }

        if (localMeta["dependencies"] is not JsonObject localDeps)
        {
            localDeps = [];
            localMeta["dependencies"] = localDeps;
        }

        var preserved = new List<string>();
        foreach (var key in PreserveDependencyKeys)
        {
            if (localDeps.ContainsKey(key) || remoteDeps[key] is not { } remoteValue)
            {
                continue;
            }

            localDeps[key] = remoteValue.DeepClone();
            preserved.Add(key);
        }

        return (merged, preserved);
    }

    /// <summary>Decode and normalize the <c>.ipynb</c> content part of a Fabric definition response.</summary>
    public static JsonObject IpynbFromDefinition(JsonObject definition)
    {
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new NotebookDefinitionException("Definition response has no parts");
        }

        var raw = SelectIpynbBytes([.. parts.Select(DecodePart)]);
        JsonNode? data;
        try
        {
            data = JsonNode.Parse(DecodeUtf8Sig(raw));
        }
        catch (Exception exc) when (exc is JsonException or DecoderFallbackException)
        {
            throw new NotebookDefinitionException($"Invalid remote .ipynb content: {exc.Message}", exc);
        }

        if (data is not JsonObject obj || !obj.ContainsKey("cells"))
        {
            throw new NotebookDefinitionException("Invalid remote .ipynb content: missing cells");
        }

        return NormalizeIpynb(obj);
    }

    /// <summary>Write a definition response to a local <c>.ipynb</c> or <c>.Notebook</c> folder; returns the path written.</summary>
    public static string UnpackDefinition(JsonObject definition, string destination, NotebookFormat? formatHint = null)
    {
        var dest = PyPath.Normalize(destination);
        if (definition["parts"] is not JsonArray { Count: > 0 } parts)
        {
            throw new NotebookDefinitionException("Definition response has no parts");
        }

        var format = formatHint;
        if (format is null)
        {
            var raw = ItemNamesString(definition["format"])?.ToLowerInvariant();
            format = raw switch
            {
                "ipynb" => NotebookFormat.Ipynb,
                "fabricgitsource" => NotebookFormat.FabricGit,
                _ => DetectFormat(dest),
            };
        }

        var decoded = parts.Select(DecodePart).ToList();
        if (format == NotebookFormat.Ipynb)
        {
            var content = SelectIpynbBytes(decoded);
            var parent = Path.GetDirectoryName(Path.GetFullPath(dest));
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.WriteAllBytes(dest, content);
            return dest;
        }

        Directory.CreateDirectory(dest);
        foreach (var (relative, payload) in decoded)
        {
            // Keep definition parts flat under the .Notebook folder.
            File.WriteAllBytes(Path.Combine(dest, PyPath.Name(relative)), payload);
        }

        return dest;
    }

    /// <summary>True when the definition includes a <c>.platform</c> part.</summary>
    public static bool DefinitionHasPlatform(JsonObject definition)
    {
        if (definition["parts"] is not JsonArray parts)
        {
            return false;
        }

        return parts.OfType<JsonObject>().Any(part =>
            PyPath.Name(part["path"] is { } p ? PyStr(p) : string.Empty) == PlatformPartPath);
    }

    internal static JsonObject Part(string path, byte[] payload) => new()
    {
        ["path"] = path,
        ["payload"] = Convert.ToBase64String(payload),
        ["payloadType"] = PayloadType,
    };

    internal static (string Path, byte[] Payload) DecodePart(JsonNode? part)
    {
        if (part is not JsonObject obj)
        {
            throw new NotebookDefinitionException("Definition part must be an object");
        }

        if (ItemNamesString(obj["path"]) is not { Length: > 0 } path)
        {
            throw new NotebookDefinitionException("Definition part is missing path");
        }

        if (ItemNamesString(obj["payload"]) is not { } payload)
        {
            throw new NotebookDefinitionException($"Definition part '{path}' is missing payload");
        }

        var payloadType = obj.TryGetPropertyValue("payloadType", out var typeNode) ? PyStr(typeNode) : PayloadType;
        if (payloadType != PayloadType)
        {
            throw new NotebookDefinitionException(
                $"Unsupported payloadType '{payloadType}' for part '{path}' (expected {PayloadType})");
        }

        try
        {
            var clean = new string([.. payload.Where(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')]);
            return (path, Convert.FromBase64String(clean));
        }
        catch (FormatException exc)
        {
            throw new NotebookDefinitionException($"Invalid base64 payload for part '{path}'", exc);
        }
    }

    private static string? FindFabricGitContent(string folder) =>
        FabricGitContentNames.Select(name => Path.Combine(folder, name)).FirstOrDefault(File.Exists);

    private static byte[] SelectIpynbBytes(IEnumerable<(string Path, byte[] Payload)> parts)
    {
        foreach (var (path, payload) in parts)
        {
            var name = PyPath.Name(path);
            if (name is IpynbPartPath or "notebook-content.ipynb" || name.EndsWith(".ipynb", StringComparison.Ordinal))
            {
                return payload;
            }
        }

        throw new NotebookDefinitionException("Definition has no .ipynb content part");
    }

    /// <summary>Strict UTF-8 decode that drops a leading BOM (Python <c>utf-8-sig</c>).</summary>
    internal static string DecodeUtf8Sig(byte[] raw)
    {
        var start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
        return StrictUtf8.GetString(raw, start, raw.Length - start);
    }

    private static string GenerateCorpusId() => Guid.NewGuid().ToString("N")[..8];

    private static bool AtLeast45(double major, double minor) => major > 4 || (major == 4 && minor >= 5);

    /// <summary>Python <c>int(x or fallback)</c>; null when not coercible.</summary>
    private static int? PyIntOr(JsonNode? node, int fallback)
    {
        switch (node)
        {
            case null:
                return fallback;
            case JsonValue v when v.GetValueKind() is JsonValueKind.False or JsonValueKind.Null:
                return fallback;
            case JsonValue v when v.GetValueKind() == JsonValueKind.True:
                return 1;
            case JsonValue v when v.GetValueKind() == JsonValueKind.Number:
                var d = double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture);
                return d == 0 ? fallback : (int)Math.Truncate(d);
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                var s = v.GetValue<string>();
                if (s.Length == 0)
                {
                    return fallback;
                }

                return int.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i) ? i : null;
            default:
                return null;
        }
    }

    private static double? NumberOf(JsonNode? node) => node switch
    {
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture),
        JsonValue v when v.GetValueKind() == JsonValueKind.True => 1,
        JsonValue v when v.GetValueKind() == JsonValueKind.False => 0,
        _ => null,
    };

    private static string? ItemNamesString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>Python <c>str(value)</c> for a JSON scalar (messages).</summary>
    private static string PyStr(JsonNode? node) => node switch
    {
        null => "None",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue v when v.GetValueKind() == JsonValueKind.True => "True",
        JsonValue v when v.GetValueKind() == JsonValueKind.False => "False",
        _ => node.ToJsonString(),
    };
}
