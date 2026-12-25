using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.Environments;

/// <summary>Environment download / create / overwrite / delete / compare (mirrors <c>environment/ops.py</c> and <c>compare.py</c>).</summary>
public static class EnvironmentOps
{
    public static readonly FabricItemKind Kind =
        new("Environment", "environments", "environment", "Environment", "Environment", "Environment(s)", "Environment");

    public static JsonObject GetDefinition(FabricClient client, string workspaceId, string environmentId) =>
        FabricItemApi.GetDefinition(client, Kind, workspaceId, environmentId);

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
        string written;
        try
        {
            var dest = EnvironmentDefinition.DetectPath(item.File);
            written = EnvironmentDefinition.UnpackDefinition(GetDefinition(client, target.WorkspaceId, target.ItemId), dest);
        }
        catch (Exception exc) when (exc is FabricApiException or EnvironmentDefinitionException or IOException or UnauthorizedAccessException)
        {
            return new OpResult(
                false, $"download failed {reference} -> {DisplayFormat.FormatLocalPath(item.File)}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"downloaded {reference} -> {DisplayFormat.FormatLocalPath(written)}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>Create or overwrite one Environment (staging content only; never publishes).</summary>
    public static OpResult Deploy(
        FabricClient client,
        WorkItem item,
        string? displayName = null,
        string? targetName = null,
        Dictionary<string, JsonObject>? originCache = null)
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
        try
        {
            (definition, sourceLabel) = ResolveSource(client, item, originCache);
        }
        catch (Exception exc) when (exc is FabricApiException or EnvironmentDefinitionException)
        {
            return new OpResult(false, $"deploy source failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        if (target.IsCreate)
        {
            var name = !string.IsNullOrEmpty(displayName) ? displayName
                : item.File is not null ? EnvironmentDefinition.DisplayNameFromPath(item.File)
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
                true, $"created {DisplayFormat.FormatItemRef(name, itemId)} from {sourceLabel}", target.WorkspaceId, itemId.Length > 0 ? itemId : null);
        }

        try
        {
            FabricItemApi.UpdateDefinition(
                client, Kind, target.WorkspaceId, target.ItemId!, definition, EnvironmentDefinition.DefinitionHasPlatform(definition));
        }
        catch (FabricApiException exc)
        {
            return new OpResult(false, $"overwrite failed {reference} from {sourceLabel}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"updated {reference} from {sourceLabel}", target.WorkspaceId, target.ItemId);
    }

    public static List<OpResult> RunDownloadBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricItemApi.RunBatch(client, Kind, items, "downloading", (item, label) => Download(client, item, label));

    public static List<OpResult> RunDeployBatch(FabricClient client, IReadOnlyList<WorkItem> items, IReadOnlyList<string>? displayNames = null)
    {
        var originCache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        return FabricItemApi.RunDeployBatch(
            client, Kind, items, displayNames, guidMaps: null, (item, name, label, _) => Deploy(client, item, name, label, originCache));
    }

    public static List<OpResult> RunDeleteBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricItemApi.RunBatch(client, Kind, items, "deleting", (item, label) => FabricItemApi.Delete(client, Kind, item, label));

    /// <summary>Multi-part diff (<c>.platform</c> excluded, text normalized, binaries as <c>&lt;binary N bytes&gt;</c>).</summary>
    public static List<CompareResult> RunCompareBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        TextCompare.RunBatch(client, Kind, items, CompareHooks(client));

    public static CompareResult Compare(FabricClient client, WorkItem item) => TextCompare.Compare(client, item, CompareHooks(client));

    private static TextCompare.Hooks CompareHooks(FabricClient client) => new(
        path =>
        {
            EnvironmentDefinition.ValidateLocal(path);
            return EnvironmentDefinition.FolderToDiffText(path);
        },
        (workspaceId, itemId) => EnvironmentDefinition.DefinitionToDiffText(GetDefinition(client, workspaceId, itemId)),
        exc => exc is EnvironmentDefinitionException);

    private static (JsonObject Definition, string Label) ResolveSource(
        FabricClient client, WorkItem item, Dictionary<string, JsonObject>? originCache)
    {
        if (item.File is not null)
        {
            return (EnvironmentDefinition.PackDefinition(item.File), DisplayFormat.FormatLocalPath(item.File));
        }

        var origin = item.Origin!;
        var label = $"origin {ItemNames.OriginRef(client, origin)}";
        var key = origin.Label();
        if (originCache is null || !originCache.TryGetValue(key, out var definition))
        {
            definition = GetDefinition(client, origin.WorkspaceId, origin.ItemId!);
            originCache?.Add(key, definition);
        }

        return (definition, label);
    }
}
