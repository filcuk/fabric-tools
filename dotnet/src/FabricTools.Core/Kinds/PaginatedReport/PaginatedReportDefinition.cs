using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Parsing;

namespace FabricTools.Kinds.PaginatedReport;

/// <summary>Invalid local or remote paginated report RDL.</summary>
public sealed class PaginatedReportDefinitionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Load, validate and normalize paginated report <c>.rdl</c> files (mirrors <c>paginated_report/definition.py</c>).</summary>
public static class PaginatedReportDefinition
{
    public const string Extension = ".rdl";
    public const string ReportType = "PaginatedReport";

    /// <summary>Cap on expanded entity text, so a hostile DTD cannot exhaust memory.</summary>
    private const long MaxEntityCharacters = 10_000_000;

    /// <summary>Append <c>.rdl</c> unless <paramref name="path"/> already has it (any case).</summary>
    public static string EnsureRdlPath(string path) =>
        PyPath.Suffix(path).Equals(Extension, StringComparison.OrdinalIgnoreCase)
            ? PyPath.Normalize(path)
            : LocalPaths.EnsureKindPathSuffix(path, Extension);

    /// <summary>Read and validate a local <c>.rdl</c>; returns the raw bytes.</summary>
    public static byte[] LoadRdl(string path)
    {
        path = EnsureRdlPath(path);
        if (!File.Exists(path))
        {
            throw new PaginatedReportDefinitionException($"rdl file not found: {path}");
        }

        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            throw new PaginatedReportDefinitionException($"cannot read rdl file {path}: {exc.Message}", exc);
        }

        return ValidateBytes(data, path);
    }

    /// <summary>Ensure <paramref name="path"/> is a readable <c>.rdl</c>; returns the path.</summary>
    public static string ValidateLocal(string path)
    {
        path = EnsureRdlPath(path);
        LoadRdl(path);
        return path;
    }

    /// <summary>Require non-empty UTF-8 XML with a <c>Report</c> root (any namespace).</summary>
    public static byte[] ValidateBytes(byte[] data, string label = "rdl")
    {
        if (data.All(b => b is (byte)' ' or (>= 0x09 and <= 0x0d)))
        {
            throw new PaginatedReportDefinitionException($"{label}: empty rdl content");
        }

        string text;
        try
        {
            text = PyText.DecodeUtf8Sig(data);
        }
        catch (DecoderFallbackException exc)
        {
            throw new PaginatedReportDefinitionException($"{label}: not valid UTF-8: {exc.Message}", exc);
        }

        string root;
        try
        {
            root = RootName(text);
        }
        catch (XmlException exc)
        {
            throw new PaginatedReportDefinitionException($"{label}: invalid XML: {exc.Message}", exc);
        }

        return root == "Report"
            ? data
            : throw new PaginatedReportDefinitionException($"{label}: expected root element 'Report', got '{root}'");
    }

    /// <summary>File stem (<c>PaginatedReport</c> when blank).</summary>
    public static string DisplayNameFromPath(string path) =>
        PyPath.Stem(path).Trim() is { Length: > 0 } stem ? stem : ReportType;

    /// <summary>Name from Get Report metadata (<c>PaginatedReport</c> when missing).</summary>
    public static string DisplayNameFromReport(JsonObject meta) =>
        PyValue.IsStr(meta["name"]) && PyValue.Str(meta["name"]).Trim() is { Length: > 0 } name ? name : ReportType;

    /// <summary>Require <c>reportType == PaginatedReport</c> on Get Report metadata.</summary>
    public static JsonObject EnsurePaginatedReport(JsonObject meta, string label = "report")
    {
        var type = meta["reportType"];
        return PyValue.IsStr(type) && PyValue.Str(type) == ReportType
            ? meta
            : throw new PaginatedReportDefinitionException(
                $"{label}: expected reportType 'PaginatedReport', got {PyValue.Repr(type)}");
    }

    /// <summary>Validate and write the bytes unchanged (creates parent folders); returns the path.</summary>
    public static string WriteRdl(byte[] data, string path)
    {
        path = EnsureRdlPath(path);
        ValidateBytes(data, path);
        if (Path.GetDirectoryName(path) is { Length: > 0 } parent)
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllBytes(path, data);
        return path;
    }

    /// <summary>Diff text: BOM dropped, <c>\n</c> newlines, trailing newline. The XML itself is not rewritten.</summary>
    public static string ToDiffText(byte[] data, string label = "rdl") => PartText.WithNewline(PartText.Decode(ValidateBytes(data, label)));

    /// <summary>
    /// Local name of the root after reading the whole document. Parsing text ignores the encoding declaration, and
    /// internal DTDs are allowed (both like Python's ElementTree); external entities are never fetched.
    /// </summary>
    private static string RootName(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Parse,
            XmlResolver = null,
            MaxCharactersFromEntities = MaxEntityCharacters,
        });
        reader.MoveToContent();
        var root = reader.LocalName;
        while (reader.Read())
        {
        }

        return root;
    }
}
