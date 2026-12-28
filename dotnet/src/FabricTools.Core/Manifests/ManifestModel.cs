using System.Text.Json.Nodes;

namespace FabricTools.Manifests;

/// <summary>Invalid or unusable deployment manifest.</summary>
public sealed class ManifestException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Pack and entry kind names stored in <c>.ftdep</c> files.</summary>
public static class ManifestKinds
{
    public const string Pack = "pack";
    public const string Notebook = "notebook";
    public const string Dataflow = "dataflow";
    public const string DataflowGen1 = "dataflow-gen1";
    public const string Pipeline = "pipeline";
    public const string Udf = "udf";
    public const string Report = "report";
    public const string OrgApp = "org-app";
    public const string VariableLibrary = "variable-library";
    public const string Environment = "environment";
    public const string PaginatedReport = "paginated-report";
    public const string SemanticModel = "semantic-model";

    /// <summary>Deploy order: models before reports, then variable libraries and environments before consumers.</summary>
    public static readonly IReadOnlyList<string> DeployOrder =
    [
        SemanticModel,
        Report,
        VariableLibrary,
        Environment,
        Notebook,
        Udf,
        Dataflow,
        DataflowGen1,
        Pipeline,
        OrgApp,
        PaginatedReport,
    ];

    public static readonly IReadOnlySet<string> ItemKinds = new HashSet<string>(DeployOrder, StringComparer.Ordinal);

    /// <summary>Kinds that honour remap path refs / CLI <c>--remap</c>.</summary>
    public static readonly IReadOnlySet<string> RemapKinds =
        new HashSet<string>([Notebook, Dataflow, Pipeline, Udf], StringComparer.Ordinal);

    /// <summary>Kinds whose entries may store run <c>parameters</c>.</summary>
    public static readonly IReadOnlySet<string> ParameterKinds =
        new HashSet<string>([Notebook, Pipeline], StringComparer.Ordinal);
}

/// <summary>
/// One pack entry. <see cref="File"/> and <see cref="Remap"/> are absolute once loaded; <see cref="Parameters"/> are the
/// run parameters (<c>notebook run</c> / <c>pipeline run</c> with <c>-m</c>).
/// </summary>
public sealed record ManifestEntry(
    string Kind,
    string WorkspaceId,
    string? File = null,
    string? ItemId = null,
    string? DisplayName = null,
    string? OriginWorkspaceId = null,
    string? OriginItemId = null,
    string? SemanticModelId = null,
    string? Remap = null,
    JsonObject? Parameters = null)
{
    public bool HasFile => File is not null;

    public bool HasOrigin => OriginWorkspaceId is not null && OriginItemId is not null;
}

/// <summary>A schema v3 pack. <see cref="Remap"/> is the optional pack-default GUID map path.</summary>
public sealed record DeploymentManifest(
    string Kind,
    IReadOnlyList<ManifestEntry> Entries,
    int SchemaVersion = Manifest.SchemaVersionV3,
    string? Remap = null);

/// <summary>Operation result shape used for manifest backfill (Python reads <c>ok</c> / <c>item_id</c> by attribute).</summary>
public interface IItemResult
{
    bool Ok { get; }

    string? ItemId { get; }

    string? SemanticModelId => null;
}
