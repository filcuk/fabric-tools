using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Definitions;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.Dataflow;

/// <summary>Dataflow Gen2 download / create / overwrite / delete / compare (mirrors <c>dataflow/ops.py</c> and <c>compare.py</c>).</summary>
public static class DataflowOps
{
    public static readonly FabricItemKind Kind = new("Dataflow", "dataflows", "dataflow", "Dataflow", "dataflow", "dataflow(s)", "Dataflow");

    public static JsonObject GetDefinition(FabricClient client, string workspaceId, string dataflowId) =>
        FabricItemApi.GetDefinition(client, Kind, workspaceId, dataflowId);

    public static OpResult Download(FabricClient client, WorkItem item, string? name = null)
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
            dest = DataflowDefinition.DetectPath(dest);
            written = DataflowDefinition.UnpackDefinition(GetDefinition(client, target.WorkspaceId, target.ItemId), dest);
        }
        catch (Exception exc) when (exc is FabricApiException or DataflowDefinitionException or IOException or UnauthorizedAccessException)
        {
            return new OpResult(
                false, $"download failed {reference} -> {DisplayFormat.FormatLocalPath(dest)}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"downloaded {reference} -> {DisplayFormat.FormatLocalPath(written)}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>
    /// Create or overwrite one dataflow from a local folder or a Fabric origin. <paramref name="guidMap"/> rewrites
    /// GUIDs in memory; <paramref name="publish"/> runs Apply Changes after a successful create/update.
    /// </summary>
    public static OpResult Deploy(
        FabricClient client,
        WorkItem item,
        string? displayName = null,
        string? targetName = null,
        Dictionary<string, JsonObject>? originCache = null,
        IReadOnlyDictionary<string, string>? guidMap = null,
        bool publish = false)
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
            (definition, sourceLabel) = ResolveSource(client, item, originCache);
            if (guidMap is { Count: > 0 })
            {
                (definition, var replaced) = GuidMap.ApplyToDefinition(definition, guidMap);
                remapSuffix = $" (remapped {replaced} GUID(s))";
            }
        }
        catch (Exception exc) when (exc is FabricApiException or DataflowDefinitionException or GuidMapException)
        {
            return new OpResult(false, $"deploy source failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        if (target.IsCreate)
        {
            var name = !string.IsNullOrEmpty(displayName) ? displayName
                : item.File is not null ? DataflowDefinition.DisplayNameFromPath(item.File)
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
            return MaybePublish(
                client,
                target.WorkspaceId,
                itemId.Length > 0 ? itemId : null,
                $"created {DisplayFormat.FormatItemRef(name, itemId)} from {sourceLabel}{remapSuffix}",
                publish);
        }

        try
        {
            FabricItemApi.UpdateDefinition(
                client, Kind, target.WorkspaceId, target.ItemId!, definition, DataflowDefinition.DefinitionHasPlatform(definition));
        }
        catch (FabricApiException exc)
        {
            return new OpResult(false, $"overwrite failed {reference} from {sourceLabel}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return MaybePublish(client, target.WorkspaceId, target.ItemId, $"updated {reference} from {sourceLabel}{remapSuffix}", publish);
    }

    public static List<OpResult> RunDownloadBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricItemApi.RunBatch(client, Kind, items, "downloading", (item, label) => Download(client, item, label));

    public static List<OpResult> RunDeployBatch(
        FabricClient client,
        IReadOnlyList<WorkItem> items,
        IReadOnlyList<string>? displayNames = null,
        IReadOnlyList<IReadOnlyDictionary<string, string>?>? guidMaps = null,
        bool publish = false)
    {
        var originCache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        return FabricItemApi.RunDeployBatch(
            client, Kind, items, displayNames, guidMaps, (item, name, label, map) => Deploy(client, item, name, label, originCache, map, publish));
    }

    public static List<OpResult> RunDeleteBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricItemApi.RunBatch(client, Kind, items, "deleting", (item, label) => FabricItemApi.Delete(client, Kind, item, label));

    /// <summary>Multi-part unified diff (JSON parts pretty-printed with sorted keys; mashup as text).</summary>
    public static List<CompareResult> RunCompareBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        TextCompare.RunBatch(client, Kind, items, CompareHooks(client));

    public static CompareResult Compare(FabricClient client, WorkItem item) => TextCompare.Compare(client, item, CompareHooks(client));

    private static TextCompare.Hooks CompareHooks(FabricClient client) => new(
        path =>
        {
            DataflowDefinition.ValidateLocal(path);
            return DataflowDefinition.FolderToDiffText(path);
        },
        (workspaceId, itemId) => DataflowDefinition.DefinitionToDiffText(GetDefinition(client, workspaceId, itemId)),
        exc => exc is DataflowDefinitionException);

    private static OpResult MaybePublish(FabricClient client, string workspaceId, string? itemId, string message, bool publish)
    {
        if (!publish)
        {
            return new OpResult(true, message, workspaceId, itemId);
        }

        if (string.IsNullOrEmpty(itemId))
        {
            return new OpResult(false, $"{message}\npublish skipped: missing dataflow id after deploy", workspaceId);
        }

        try
        {
            client.RunDataflowApplyChanges(workspaceId, itemId);
        }
        catch (FabricApiException exc)
        {
            return new OpResult(false, $"{message}\npublish (Apply Changes) failed: {exc.Message}", workspaceId, itemId);
        }

        return new OpResult(true, $"{message} (published)", workspaceId, itemId);
    }

    private static (JsonObject Definition, string Label) ResolveSource(
        FabricClient client, WorkItem item, Dictionary<string, JsonObject>? originCache)
    {
        if (item.File is not null)
        {
            return (DataflowDefinition.PackDefinition(item.File), DisplayFormat.FormatLocalPath(item.File));
        }

        var origin = item.Origin!;
        var label = $"origin {ItemNames.OriginRef(client, origin)}";
        var key = origin.Label();
        if (originCache is not null && originCache.TryGetValue(key, out var cached))
        {
            return (cached, label);
        }

        var definition = GetDefinition(client, origin.WorkspaceId, origin.ItemId!);
        originCache?.Add(key, definition);
        return (definition, label);
    }
}
