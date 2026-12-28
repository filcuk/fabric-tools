using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.VariableLibrary;

/// <summary>Variable Library download / create / overwrite / delete / compare (mirrors <c>variable_library/ops.py</c> and <c>compare.py</c>).</summary>
public static class VariableLibraryOps
{
    public static readonly FabricItemKind Kind =
        new("VariableLibrary", "variableLibraries", "variable-library", "Variable Library", "Variable Library", "Variable Library item(s)", "Variable Library");

    public static JsonObject GetDefinition(FabricClient client, string workspaceId, string variableLibraryId) =>
        FabricItemApi.GetDefinition(client, Kind, workspaceId, variableLibraryId);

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
            var dest = VariableLibraryDefinition.DetectPath(item.File);
            written = VariableLibraryDefinition.UnpackDefinition(GetDefinition(client, target.WorkspaceId, target.ItemId), dest);
        }
        catch (Exception exc) when (exc is FabricApiException or VariableLibraryDefinitionException or IOException or UnauthorizedAccessException)
        {
            return new OpResult(
                false, $"download failed {reference} -> {DisplayFormat.FormatLocalPath(item.File)}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"downloaded {reference} -> {DisplayFormat.FormatLocalPath(written)}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>Create or overwrite one Variable Library (values are never bound to consumers).</summary>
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
        catch (Exception exc) when (exc is FabricApiException or VariableLibraryDefinitionException)
        {
            return new OpResult(false, $"deploy source failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        if (target.IsCreate)
        {
            var name = !string.IsNullOrEmpty(displayName) ? displayName
                : item.File is not null ? VariableLibraryDefinition.DisplayNameFromPath(item.File)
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
                client, Kind, target.WorkspaceId, target.ItemId!, definition, VariableLibraryDefinition.DefinitionHasPlatform(definition));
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

    /// <summary>Stable multi-part JSON diff (<c>.platform</c> excluded, keys sorted).</summary>
    public static List<CompareResult> RunCompareBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        TextCompare.RunBatch(client, Kind, items, CompareHooks(client));

    public static CompareResult Compare(FabricClient client, WorkItem item) => TextCompare.Compare(client, item, CompareHooks(client));

    private static TextCompare.Hooks CompareHooks(FabricClient client) => new(
        path =>
        {
            VariableLibraryDefinition.ValidateLocal(path);
            return VariableLibraryDefinition.FolderToDiffText(path);
        },
        (workspaceId, itemId) => VariableLibraryDefinition.DefinitionToDiffText(GetDefinition(client, workspaceId, itemId)),
        exc => exc is VariableLibraryDefinitionException);

    private static (JsonObject Definition, string Label) ResolveSource(
        FabricClient client, WorkItem item, Dictionary<string, JsonObject>? originCache)
    {
        if (item.File is not null)
        {
            return (VariableLibraryDefinition.PackDefinition(item.File), DisplayFormat.FormatLocalPath(item.File));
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
