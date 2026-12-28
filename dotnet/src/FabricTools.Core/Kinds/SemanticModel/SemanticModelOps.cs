using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.SemanticModel;

/// <summary>Semantic model download / create / overwrite / delete / compare (mirrors <c>semantic_model/ops.py</c> and <c>compare.py</c>).</summary>
public static class SemanticModelOps
{
    public static readonly FabricItemKind Kind =
        new("SemanticModel", "semanticModels", "semantic-model", "Semantic model", "semantic model", "semantic model(s)", "SemanticModel");

    public static JsonObject GetDefinition(FabricClient client, string workspaceId, string semanticModelId) =>
        FabricItemApi.GetDefinition(client, Kind, workspaceId, semanticModelId);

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
        var dest = SemanticModelDefinition.DetectPath(item.File);
        string written;
        try
        {
            written = SemanticModelDefinition.UnpackDefinition(GetDefinition(client, target.WorkspaceId, target.ItemId), dest);
        }
        catch (Exception exc) when (exc is FabricApiException or SemanticModelDefinitionException or IOException or UnauthorizedAccessException)
        {
            return new OpResult(
                false, $"download failed {reference} -> {DisplayFormat.FormatLocalPath(dest)}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"downloaded {reference} -> {DisplayFormat.FormatLocalPath(written)}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>Create or overwrite one semantic model from a local folder or a Fabric origin.</summary>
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
        catch (Exception exc) when (exc is FabricApiException or SemanticModelDefinitionException)
        {
            return new OpResult(false, $"deploy source failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        if (target.IsCreate)
        {
            var name = !string.IsNullOrEmpty(displayName) ? displayName
                : item.File is not null ? SemanticModelDefinition.DisplayNameFromPath(item.File)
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
                client, Kind, target.WorkspaceId, target.ItemId!, definition, SemanticModelDefinition.DefinitionHasPlatform(definition));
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

    /// <summary>Multi-part diff of every part (JSON / <c>.pbism</c> / <c>.bim</c> pretty-printed; <c>.platform</c> included).</summary>
    public static List<CompareResult> RunCompareBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        TextCompare.RunBatch(client, Kind, items, CompareHooks(client));

    public static CompareResult Compare(FabricClient client, WorkItem item) => TextCompare.Compare(client, item, CompareHooks(client));

    private static TextCompare.Hooks CompareHooks(FabricClient client) => new(
        path =>
        {
            SemanticModelDefinition.ValidateLocal(path);
            return SemanticModelDefinition.FolderToDiffText(path);
        },
        (workspaceId, itemId) => SemanticModelDefinition.DefinitionToDiffText(GetDefinition(client, workspaceId, itemId)),
        exc => exc is SemanticModelDefinitionException);

    private static (JsonObject Definition, string Label) ResolveSource(
        FabricClient client, WorkItem item, Dictionary<string, JsonObject>? originCache)
    {
        if (item.File is not null)
        {
            return (SemanticModelDefinition.PackDefinition(item.File), DisplayFormat.FormatLocalPath(item.File));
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
