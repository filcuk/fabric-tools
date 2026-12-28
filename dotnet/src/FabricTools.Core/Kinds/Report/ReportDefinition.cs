using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Kinds.SemanticModel;
using FabricTools.Parsing;

namespace FabricTools.Kinds.Report;

/// <summary>Invalid local report path or definition payload (Python <c>DefinitionError</c>).</summary>
public sealed class ReportDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Parsed <c>definition.pbir</c> dataset binding; <see cref="Kind"/> is <c>byPath</c>, <c>byConnection</c> or <c>none</c>.</summary>
public sealed record DatasetReference(string Kind, string? ByPath = null, string? ConnectionString = null, string? SemanticModelId = null)
{
    public const string ByPathKind = "byPath";
    public const string ByConnectionKind = "byConnection";
    public const string NoneKind = "none";
}

/// <summary>Local report folder plus an optional packable sibling / <c>byPath</c> semantic model.</summary>
public sealed record LocalJoin(string ReportPath, string? ModelPath, DatasetReference Reference);

/// <summary>Pack and unpack Fabric report definitions; parse and rewrite <c>definition.pbir</c> (mirrors <c>report/definition.py</c>).</summary>
public static partial class ReportDefinition
{
    public const string PbirPart = "definition.pbir";
    public const string ReportJsonPart = "report.json";
    public const string DefinitionDir = "definition";
    public const string PlatformPart = ".platform";
    public const string PbipSuffix = ".pbip";
    public const string Pbir = "PBIR";
    public const string PbirLegacy = "PBIR-Legacy";
    public const string PbipSchema = "https://developer.microsoft.com/json-schemas/fabric/pbip/pbipProperties/1.0.0/schema.json";
    private static readonly string[] Suffixes = [".Report", ".report"];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>True when <paramref name="name"/> looks like a Fabric Git <c>*.Report</c> folder.</summary>
    public static bool IsFolderName(string name) => Suffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal));

    /// <summary>True when <paramref name="path"/> has a <c>.pbix</c> suffix.</summary>
    public static bool IsPbix(string path) => PyPath.Suffix(path).Equals(".pbix", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Bare stems gain <c>.Report</c>; existing bare folders holding <c>definition.pbir</c> are kept. <c>.pbix</c> is rejected
    /// (PBIX uses import / export).
    /// </summary>
    public static string DetectPath(string path)
    {
        if (IsPbix(path))
        {
            throw new ReportDefinitionException(
                $"Unsupported report folder path '{PyPath.Normalize(path)}' (.pbix is not a Fabric definition folder; use PBIX import/export ops instead).");
        }

        return LocalPaths.EnsureKindPathSuffix(path, ".Report", Suffixes, p => Directory.Exists(p) && File.Exists(Path.Combine(p, PbirPart)));
    }

    /// <summary>Keep <c>.pbix</c> download paths; otherwise ensure a <c>*.Report</c> folder path.</summary>
    public static string NormalizeDownloadPath(string path) => IsPbix(path) ? path : DetectPath(path);

    /// <summary>Default display name from a local <c>*.Report</c> folder or <c>.pbix</c> stem.</summary>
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

        return IsPbix(path) ? PyPath.Stem(path) : name;
    }

    /// <summary><c>PBIR</c> when <c>definition/</c> holds files, otherwise <c>PBIR-Legacy</c> (validates first).</summary>
    public static string DetectFormat(string path) => HasPbirFiles(ValidateLocal(path)) ? Pbir : PbirLegacy;

    /// <summary>Ensure <paramref name="path"/> is a packable report folder; returns the folder path.</summary>
    public static string ValidateLocal(string path)
    {
        var folder = DetectPath(path);
        if (!Directory.Exists(folder))
        {
            throw new ReportDefinitionException($"Report folder not found: {folder}");
        }

        if (!File.Exists(Path.Combine(folder, PbirPart)))
        {
            throw new ReportDefinitionException($"Report folder is missing '{PbirPart}': {folder}");
        }

        LoadPbir(folder);
        var hasPbir = HasPbirFiles(folder);
        var hasLegacy = File.Exists(Path.Combine(folder, ReportJsonPart));
        if (hasPbir && hasLegacy)
        {
            throw new ReportDefinitionException(
                $"report folder has both '{DefinitionDir}/' and '{ReportJsonPart}' (use one format): {folder}");
        }

        if (!hasPbir && !hasLegacy)
        {
            throw new ReportDefinitionException(
                $"report folder needs '{DefinitionDir}/' (PBIR) or '{ReportJsonPart}' (PBIR-Legacy): {folder}");
        }

        return folder;
    }

    /// <summary>Parse <c>definition.pbir</c> from a report folder (or the file itself).</summary>
    public static JsonObject LoadPbir(string path)
    {
        var file = Directory.Exists(path) ? Path.Combine(path, PbirPart) : path;
        JsonNode? data;
        try
        {
            data = JsonNode.Parse(PyText.DecodeUtf8Sig(File.ReadAllBytes(file)));
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or DecoderFallbackException or JsonException)
        {
            throw new ReportDefinitionException($"invalid {PbirPart}: {exc.Message}", exc);
        }

        return data as JsonObject ?? throw new ReportDefinitionException($"{PbirPart} must be a JSON object");
    }

    /// <summary>Parse <c>datasetReference</c> of a <c>definition.pbir</c> object.</summary>
    public static DatasetReference ParseDatasetReference(JsonObject pbir)
    {
        if (pbir["datasetReference"] is not JsonObject reference)
        {
            return new DatasetReference(DatasetReference.NoneKind);
        }

        if (reference["byPath"] is JsonObject byPath && DefinitionParts.StringOf(byPath["path"]) is { } path && path.Trim().Length > 0)
        {
            return new DatasetReference(DatasetReference.ByPathKind, ByPath: path.Trim());
        }

        if (reference["byConnection"] is JsonObject byConnection)
        {
            var connection = DefinitionParts.StringOf(byConnection["connectionString"])?.Trim();
            string? modelId = null;
            if (!string.IsNullOrEmpty(connection) && SemanticModelIdPattern().Match(connection) is { Success: true } match)
            {
                modelId = match.Groups[1].Value;
            }

            if (modelId is null)
            {
                var raw = PyValue.Truthy(byConnection["pbiServiceModelId"]) ? byConnection["pbiServiceModelId"] : byConnection["semanticModelId"];
                if (DefinitionParts.StringOf(raw) is { } id && id.Trim().Length > 0)
                {
                    modelId = id.Trim();
                }
            }

            return new DatasetReference(
                DatasetReference.ByConnectionKind, ConnectionString: string.IsNullOrEmpty(connection) ? null : connection, SemanticModelId: modelId);
        }

        return new DatasetReference(DatasetReference.NoneKind);
    }

    /// <summary>Copy of <paramref name="pbir"/> bound via <c>byConnection</c> to <paramref name="semanticModelId"/>.</summary>
    public static JsonObject RewriteToByConnection(JsonObject pbir, string semanticModelId)
    {
        if (semanticModelId.Trim().Length == 0)
        {
            throw new ReportDefinitionException("semantic_model_id is required for byConnection rewrite");
        }

        var updated = (JsonObject)pbir.DeepClone();
        updated["datasetReference"] = new JsonObject
        {
            ["byConnection"] = new JsonObject { ["connectionString"] = $"semanticmodelid={semanticModelId.Trim()}" },
        };
        return updated;
    }

    /// <summary>Copy of <paramref name="pbir"/> bound via <c>byPath</c> to a local semantic model folder.</summary>
    public static JsonObject RewriteToByPath(JsonObject pbir, string relativePath)
    {
        if (relativePath.Trim().Length == 0)
        {
            throw new ReportDefinitionException("relative_path is required for byPath rewrite");
        }

        var updated = (JsonObject)pbir.DeepClone();
        updated["datasetReference"] = new JsonObject
        {
            ["byPath"] = new JsonObject { ["path"] = relativePath.Trim().Replace('\\', '/') },
        };
        return updated;
    }

    /// <summary>Sibling <c>{stem}.pbip</c> shortcut path for a <c>*.Report</c> folder.</summary>
    public static string PbipPathFor(string reportFolder) =>
        PyPath.WithName(reportFolder, DisplayNameFromPath(reportFolder) + PbipSuffix);

    /// <summary>Write the Power BI Desktop <c>.pbip</c> shortcut next to <paramref name="reportFolder"/>.</summary>
    public static string WritePbip(string reportFolder)
    {
        var payload = new JsonObject
        {
            ["$schema"] = PbipSchema,
            ["version"] = "1.0",
            ["artifacts"] = new JsonArray(new JsonObject { ["report"] = new JsonObject { ["path"] = PyPath.Name(reportFolder) } }),
            ["settings"] = new JsonObject { ["enableAutoRecovery"] = true },
        };
        var path = PbipPathFor(reportFolder);
        WriteText(path, PyJson.Dumps(payload) + "\n");
        return path;
    }

    /// <summary>Write <c>definition.pbir</c> into a report folder.</summary>
    public static string WritePbir(string folder, JsonObject pbir)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, PbirPart);
        WriteText(path, PyJson.Dumps(pbir) + "\n");
        return path;
    }

    /// <summary>
    /// Validate a report folder and resolve a packable model: <c>byPath</c> must point at a valid <c>*.SemanticModel</c>
    /// (error otherwise); without it a same-stem sibling is used when valid. <c>byConnection</c> alone never joins.
    /// </summary>
    public static LocalJoin ResolveLocalJoin(string path)
    {
        var report = ValidateLocal(path);
        var reference = ParseDatasetReference(LoadPbir(report));
        string? modelPath = null;
        if (reference is { Kind: DatasetReference.ByPathKind, ByPath: { } byPath })
        {
            try
            {
                modelPath = SemanticModelDefinition.ValidateLocal(Path.GetFullPath(Path.Combine(report, byPath)));
            }
            catch (SemanticModelDefinitionException exc)
            {
                throw new ReportDefinitionException($"report byPath '{byPath}' is not a packable semantic model: {exc.Message}", exc);
            }
        }
        else if (SiblingModelCandidate(report) is { } sibling)
        {
            try
            {
                modelPath = SemanticModelDefinition.ValidateLocal(sibling);
            }
            catch (SemanticModelDefinitionException)
            {
                modelPath = null;
            }
        }

        return new LocalJoin(report, modelPath, reference);
    }

    /// <summary>The sibling / <c>byPath</c> model folder when joinable, else null.</summary>
    public static string? PackableLocalModel(string path) => ResolveLocalJoin(path).ModelPath;

    /// <summary>Fabric definition (all folder files plus <c>format</c>); <paramref name="pbirOverride"/> replaces <c>definition.pbir</c>.</summary>
    public static JsonObject PackDefinition(string path, JsonObject? pbirOverride = null)
    {
        var folder = ValidateLocal(path);
        JsonObject definition;
        try
        {
            definition = DefinitionParts.PackDefinition(folder, HasPbirFiles(folder) ? Pbir : PbirLegacy);
        }
        catch (DefinitionPartsException exc)
        {
            throw new ReportDefinitionException(exc.Message, exc);
        }

        return pbirOverride is null ? definition : ReplacePbirPart(definition, pbirOverride);
    }

    /// <summary>Copy of <paramref name="definition"/> whose <c>definition.pbir</c> part is <paramref name="pbir"/> (appended when absent).</summary>
    public static JsonObject ReplacePbirPart(JsonObject definition, JsonObject pbir)
    {
        var encoded = DefinitionParts.EncodePart(PbirPart, Encoding.UTF8.GetBytes(PyJson.Dumps(pbir)));
        var parts = new JsonArray();
        var replaced = false;
        foreach (var part in definition["parts"] as JsonArray ?? [])
        {
            if (part is JsonObject obj && DefinitionParts.StringOf(obj["path"]) == PbirPart)
            {
                parts.Add(encoded.DeepClone());
                replaced = true;
            }
            else
            {
                parts.Add(part?.DeepClone());
            }
        }

        if (!replaced)
        {
            parts.Add(encoded);
        }

        var output = (JsonObject)definition.DeepClone();
        output["parts"] = parts;
        return output;
    }

    /// <summary>Write a Fabric definition response to a local report folder (all parts).</summary>
    public static string UnpackDefinition(JsonObject definition, string destination)
    {
        try
        {
            return DefinitionParts.UnpackDefinition(definition, destination);
        }
        catch (DefinitionPartsException exc)
        {
            throw new ReportDefinitionException(exc.Message, exc);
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
            throw new ReportDefinitionException("Definition response has no parts");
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
                throw new ReportDefinitionException(exc.Message, exc);
            }
        }

        return output;
    }

    /// <summary>Every file under a validated local report folder keyed by forward-slash relative path.</summary>
    public static Dictionary<string, byte[]> FolderPayloads(string path)
    {
        var folder = ValidateLocal(path);
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal);
    }

    public static string DefinitionToDiffText(JsonObject definition) => PayloadsToDiffText(PartPayloads(definition));

    public static string FolderToDiffText(string path) => PayloadsToDiffText(FolderPayloads(path));

    /// <summary>
    /// Treat a local <c>byPath</c> bind as equal to the remote <c>byConnection</c> bind (joined download writes
    /// <c>byPath</c> for Desktop; joined deploy rewrites it back).
    /// </summary>
    public static Dictionary<string, byte[]> AlignLocalBindForDiff(Dictionary<string, byte[]> local, IReadOnlyDictionary<string, byte[]> remote)
    {
        if (!local.TryGetValue(PbirPart, out var localRaw) || !remote.TryGetValue(PbirPart, out var remoteRaw))
        {
            return local;
        }

        JsonNode? localPbir;
        JsonNode? remotePbir;
        try
        {
            localPbir = JsonNode.Parse(PyText.DecodeUtf8Sig(localRaw));
            remotePbir = JsonNode.Parse(PyText.DecodeUtf8Sig(remoteRaw));
        }
        catch (Exception exc) when (exc is DecoderFallbackException or JsonException)
        {
            return local;
        }

        if (localPbir is not JsonObject localObj || remotePbir is not JsonObject remoteObj
            || ParseDatasetReference(localObj).Kind != DatasetReference.ByPathKind
            || ParseDatasetReference(remoteObj).Kind != DatasetReference.ByConnectionKind)
        {
            return local;
        }

        var aligned = (JsonObject)localObj.DeepClone();
        aligned["datasetReference"] = remoteObj["datasetReference"]!.DeepClone();
        return new Dictionary<string, byte[]>(local, StringComparer.Ordinal) { [PbirPart] = Encoding.UTF8.GetBytes(PyJson.DumpsCompact(aligned)) };
    }

    /// <summary>
    /// <c>=== path ===</c> sections in code-point path order. <c>StaticResources/</c> non-JSON and non-UTF-8 parts are
    /// <c>&lt;binary N bytes&gt;</c>; <c>.json</c> / <c>.pbir</c> / <c>.pbism</c> / <c>.bim</c> are pretty-printed with sorted keys.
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
        var lower = name.ToLowerInvariant();
        if (lower.StartsWith("staticresources/", StringComparison.Ordinal) && !lower.EndsWith(".json", StringComparison.Ordinal))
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

        var json = lower.EndsWith(".json", StringComparison.Ordinal) || lower.EndsWith(".pbir", StringComparison.Ordinal)
            || lower.EndsWith(".pbism", StringComparison.Ordinal) || lower.EndsWith(".bim", StringComparison.Ordinal);
        return (json ? PartText.PrettySortedJson(text) : null) ?? PartText.WithNewline(text);
    }

    private static bool HasPbirFiles(string folder)
    {
        var definition = Path.Combine(folder, DefinitionDir);
        return Directory.Exists(definition) && Directory.EnumerateFiles(definition, "*", SearchOption.AllDirectories).Any();
    }

    private static string? SiblingModelCandidate(string report)
    {
        var stem = DisplayNameFromPath(report);
        foreach (var name in new[] { $"{stem}.SemanticModel", $"{stem}.semanticmodel" })
        {
            var candidate = PyPath.WithName(report, name);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Python <c>write_text</c> (text mode: <c>\n</c> becomes the platform newline).</summary>
    private static void WriteText(string path, string text) =>
        File.WriteAllText(path, text.Replace("\n", System.Environment.NewLine, StringComparison.Ordinal), Utf8NoBom);

    [GeneratedRegex(@"semanticmodelid\s*=\s*([0-9a-fA-F-]{36})", RegexOptions.IgnoreCase)]
    private static partial Regex SemanticModelIdPattern();
}
