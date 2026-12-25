using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Definitions;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.Pipeline;

/// <summary>DataPipeline download / create / overwrite / delete / compare (mirrors <c>pipeline/ops.py</c> and <c>compare.py</c>).</summary>
public static class PipelineOps
{
    public static readonly FabricItemKind Kind =
        new("DataPipeline", "dataPipelines", "pipeline", "Pipeline", "pipeline", "pipeline(s)", "DataPipeline");

    public static JsonObject GetDefinition(FabricClient client, string workspaceId, string pipelineId) =>
        FabricItemApi.GetDefinition(client, Kind, workspaceId, pipelineId);

    public static OpResult Download(FabricClient client, WorkItem item, bool includeSchedules = false, string? name = null)
    {
        if (item.Target?.ItemId is null)
        {
            return new OpResult(false, "download requires workspace:artifact target");
        }

        if (item.File is null)
        {
            return new OpResult(false, "download requires a local --target path");
        }

        var target = item.Target;
        var reference = DisplayFormat.FormatItemRef(name, target.ItemId);
        var dest = item.File;
        string written;
        try
        {
            dest = PipelineDefinition.DetectPath(dest);
            written = PipelineDefinition.UnpackDefinition(GetDefinition(client, target.WorkspaceId, target.ItemId), dest, includeSchedules);
        }
        catch (Exception exc) when (exc is FabricApiException or PipelineDefinitionException or IOException or UnauthorizedAccessException)
        {
            return new OpResult(
                false, $"download failed {reference} -> {DisplayFormat.FormatLocalPath(dest)}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"downloaded {reference} -> {DisplayFormat.FormatLocalPath(written)}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>
    /// Create or overwrite one pipeline from a local folder or a Fabric origin. Default is pipeline-only: source
    /// <c>.schedules</c> are omitted and an overwrite reattaches the target's existing ones;
    /// <paramref name="includeSchedules"/> syncs them from the source instead.
    /// </summary>
    public static OpResult Deploy(
        FabricClient client,
        WorkItem item,
        string? displayName = null,
        string? targetName = null,
        Dictionary<string, JsonObject>? originCache = null,
        bool includeSchedules = false,
        IReadOnlyDictionary<string, string>? guidMap = null)
    {
        if (item.Target is null)
        {
            return new OpResult(false, "deploy requires a --target");
        }

        if (item.File is null && item.Origin is null)
        {
            return new OpResult(false, "deploy requires a local path or remote --origin");
        }

        if (item.File is not null && item.Origin is not null)
        {
            return new OpResult(false, "deploy cannot mix a local path and a remote --origin");
        }

        var target = item.Target;
        var reference = DisplayFormat.FormatItemRef(targetName, target.ItemId);
        JsonObject definition;
        string sourceLabel;
        var remapSuffix = string.Empty;
        try
        {
            (definition, sourceLabel) = ResolveSource(client, item, originCache, includeSchedules);
            if (guidMap is { Count: > 0 })
            {
                (definition, var replaced) = GuidMap.ApplyToDefinition(definition, guidMap);
                remapSuffix = $" (remapped {replaced} GUID(s))";
            }
        }
        catch (Exception exc) when (exc is FabricApiException or PipelineDefinitionException or GuidMapException)
        {
            return new OpResult(false, $"deploy source failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        if (target.IsCreate)
        {
            var name = !string.IsNullOrEmpty(displayName) ? displayName
                : item.File is not null ? PipelineDefinition.DisplayNameFromPath(item.File)
                : FabricItemApi.OriginDisplayName(client, Kind, item.Origin!);
            JsonObject created;
            try
            {
                created = FabricItemApi.Create(client, Kind, target.WorkspaceId, name, definition);
            }
            catch (FabricApiException exc)
            {
                return new OpResult(
                    false,
                    $"create failed in workspace {DisplayFormat.FormatGuid(target.WorkspaceId)} from {sourceLabel}: {exc.Message}",
                    target.WorkspaceId);
            }

            var itemId = ItemNames.Truthy(created["id"]) ?? string.Empty;
            return new OpResult(
                true,
                $"created {DisplayFormat.FormatItemRef(name, itemId)} from {sourceLabel}{remapSuffix}",
                target.WorkspaceId,
                itemId.Length > 0 ? itemId : null);
        }

        var preserved = false;
        try
        {
            if (!includeSchedules)
            {
                (definition, preserved) = PipelineDefinition.WithRemoteSchedules(
                    definition, GetDefinition(client, target.WorkspaceId, target.ItemId!));
            }

            FabricItemApi.UpdateDefinition(
                client, Kind, target.WorkspaceId, target.ItemId!, definition, PipelineDefinition.DefinitionHasPlatform(definition));
        }
        catch (Exception exc) when (exc is FabricApiException or PipelineDefinitionException)
        {
            return new OpResult(false, $"overwrite failed {reference} from {sourceLabel}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        var suffix = preserved ? " (preserved remote schedules)" : string.Empty;
        return new OpResult(true, $"updated {reference} from {sourceLabel}{suffix}{remapSuffix}", target.WorkspaceId, target.ItemId);
    }

    public static List<OpResult> RunDownloadBatch(FabricClient client, IReadOnlyList<WorkItem> items, bool includeSchedules = false) =>
        FabricItemApi.RunBatch(client, Kind, items, "downloading", (item, label) => Download(client, item, includeSchedules, label));

    public static List<OpResult> RunDeployBatch(
        FabricClient client,
        IReadOnlyList<WorkItem> items,
        IReadOnlyList<string>? displayNames = null,
        bool includeSchedules = false,
        IReadOnlyList<IReadOnlyDictionary<string, string>?>? guidMaps = null)
    {
        var originCache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        return FabricItemApi.RunDeployBatch(
            client,
            Kind,
            items,
            displayNames,
            guidMaps,
            (item, name, label, map) => Deploy(client, item, name, label, originCache, includeSchedules, map));
    }

    public static List<OpResult> RunDeleteBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricItemApi.RunBatch(client, Kind, items, "deleting", (item, label) => FabricItemApi.Delete(client, Kind, item, label));

    /// <summary>Normalized JSON diff of <c>pipeline-content.json</c> (plus <c>.schedules</c> with <paramref name="includeSchedules"/>).</summary>
    public static List<CompareResult> RunCompareBatch(FabricClient client, IReadOnlyList<WorkItem> items, bool includeSchedules = false) =>
        TextCompare.RunBatch(client, Kind, items, CompareHooks(client, includeSchedules));

    public static CompareResult Compare(FabricClient client, WorkItem item, bool includeSchedules = false) =>
        TextCompare.Compare(client, item, CompareHooks(client, includeSchedules));

    private static TextCompare.Hooks CompareHooks(FabricClient client, bool includeSchedules) => new(
        path =>
        {
            PipelineDefinition.ValidateLocal(path);
            return PipelineDefinition.FolderToDiffText(path, includeSchedules);
        },
        (workspaceId, itemId) => PipelineDefinition.DefinitionToDiffText(GetDefinition(client, workspaceId, itemId), includeSchedules),
        exc => exc is PipelineDefinitionException);

    private static (JsonObject Definition, string Label) ResolveSource(
        FabricClient client, WorkItem item, Dictionary<string, JsonObject>? originCache, bool includeSchedules)
    {
        if (item.File is not null)
        {
            return (PipelineDefinition.PackDefinition(item.File, includeSchedules), DisplayFormat.FormatLocalPath(item.File));
        }

        var origin = item.Origin!;
        var label = $"origin {ItemNames.OriginRef(client, origin)}";
        var key = origin.Label();
        if (originCache is null || !originCache.TryGetValue(key, out var definition))
        {
            definition = GetDefinition(client, origin.WorkspaceId, origin.ItemId!);
            originCache?.Add(key, definition);
        }

        return (includeSchedules ? definition : PipelineDefinition.WithoutSchedules(definition), label);
    }
}
