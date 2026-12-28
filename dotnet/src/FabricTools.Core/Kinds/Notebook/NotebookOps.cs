using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Definitions;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.Notebook;

/// <summary>Notebook download / create / overwrite / delete (mirrors <c>notebook/ops.py</c>).</summary>
public static class NotebookOps
{
    /// <summary>Download one remote notebook definition to a local path.</summary>
    public static OpResult DownloadNotebook(FabricClient client, WorkItem item, string? name = null)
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
        NotebookFormat format;
        try
        {
            dest = NotebookDefinition.EnsureNotebookPath(dest);
            format = NotebookDefinition.DetectFormat(dest);
        }
        catch (NotebookDefinitionException exc)
        {
            return new OpResult(false, exc.Message, target.WorkspaceId, target.ItemId);
        }

        string written;
        try
        {
            var definition = GetNotebookDefinition(client, target.WorkspaceId, target.ItemId, format);
            written = NotebookDefinition.UnpackDefinition(definition, dest, format);
        }
        catch (Exception exc) when (exc is FabricApiException or NotebookDefinitionException)
        {
            return new OpResult(
                false,
                $"download failed {reference} -> {DisplayFormat.FormatLocalPath(dest)}: {exc.Message}",
                target.WorkspaceId,
                target.ItemId);
        }

        return new OpResult(true, $"downloaded {reference} -> {DisplayFormat.FormatLocalPath(written)}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>
    /// Create or overwrite one notebook from a local path or Fabric origin. With
    /// <paramref name="guidMap"/>, source→target GUIDs in definition text are rewritten in memory
    /// first; on overwrite the target lakehouse/environment preserve still runs after remap.
    /// </summary>
    public static OpResult DeployNotebook(
        FabricClient client,
        WorkItem item,
        string? displayName = null,
        string? targetName = null,
        IReadOnlyList<int>? cellIndices = null,
        Dictionary<string, JsonObject>? originDefinitionCache = null,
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

        if (cellIndices is not null)
        {
            return DeploySelectiveCells(client, item, reference, cellIndices, guidMap);
        }

        JsonObject definition;
        string sourceLabel;
        var remapSuffix = string.Empty;
        try
        {
            (definition, sourceLabel) = ResolveSourceDefinition(client, item, originDefinitionCache);
            if (guidMap is { Count: > 0 })
            {
                (definition, var replaced) = GuidMap.ApplyToDefinition(definition, guidMap);
                remapSuffix = $" (remapped {replaced} GUID(s))";
            }
        }
        catch (Exception exc) when (exc is FabricApiException or NotebookDefinitionException or GuidMapException)
        {
            return new OpResult(false, $"deploy source failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        if (target.IsCreate)
        {
            var name = displayName;
            if (string.IsNullOrEmpty(name))
            {
                if (item.File is not null)
                {
                    name = Compat.PyPath.Name(item.File);
                }
                else
                {
                    try
                    {
                        var meta = client.GetItem(item.Origin!.WorkspaceId, item.Origin.ItemId!);
                        name = ItemNames.Truthy(meta["displayName"]) ?? ItemNames.Truthy(meta["name"]) ?? "Notebook";
                    }
                    catch (FabricApiException)
                    {
                        name = "Notebook";
                    }
                }
            }

            JsonObject created;
            try
            {
                created = CreateNotebook(client, target.WorkspaceId, name, definition);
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

        var preserved = new List<string>();
        try
        {
            if (item.Origin is not null)
            {
                var originNotebook = NotebookDefinition.IpynbFromDefinition(definition);
                var stripped = NotebookDefinition.StripPreservedDependencies(originNotebook);
                var remoteNotebook = NotebookDefinition.IpynbFromDefinition(
                    GetNotebookDefinition(client, target.WorkspaceId, target.ItemId!, NotebookFormat.Ipynb));
                (var merged, preserved) = NotebookDefinition.MergeRemoteDependencies(stripped, remoteNotebook);
                definition = NotebookDefinition.PackIpynbObject(merged);
            }
            else if (NotebookDefinition.DetectFormat(item.File!) == NotebookFormat.Ipynb)
            {
                var localNotebook = NotebookDefinition.IpynbFromDefinition(definition);
                var remoteNotebook = NotebookDefinition.IpynbFromDefinition(
                    GetNotebookDefinition(client, target.WorkspaceId, target.ItemId!, NotebookFormat.Ipynb));
                (var merged, preserved) = NotebookDefinition.MergeRemoteDependencies(localNotebook, remoteNotebook);
                if (preserved.Count > 0)
                {
                    definition = NotebookDefinition.PackIpynbObject(merged);
                }
            }

            UpdateNotebookDefinition(
                client, target.WorkspaceId, target.ItemId!, definition, NotebookDefinition.DefinitionHasPlatform(definition));
        }
        catch (Exception exc) when (exc is FabricApiException or NotebookDefinitionException)
        {
            return new OpResult(false, $"overwrite failed {reference} from {sourceLabel}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        var suffix = preserved.Count > 0 ? $" (preserved remote {string.Join(", ", preserved)})" : string.Empty;
        return new OpResult(true, $"updated {reference} from {sourceLabel}{suffix}{remapSuffix}", target.WorkspaceId, target.ItemId);
    }

    private static (JsonObject Definition, string Label) ResolveSourceDefinition(
        FabricClient client, WorkItem item, Dictionary<string, JsonObject>? cache)
    {
        if (item.File is not null)
        {
            return (NotebookDefinition.PackDefinition(item.File), DisplayFormat.FormatLocalPath(item.File));
        }

        var origin = item.Origin!;
        var label = $"origin {ItemNames.OriginRef(client, origin)}";
        var key = origin.Label();
        if (cache is not null && cache.TryGetValue(key, out var cached))
        {
            return (cached, label);
        }

        var definition = GetNotebookDefinition(client, origin.WorkspaceId, origin.ItemId!, NotebookFormat.Ipynb);
        if (cache is not null)
        {
            cache[key] = definition;
        }

        return (definition, label);
    }

    /// <summary>Fetch the remote notebook, replace the selected cells from local, then update.</summary>
    private static OpResult DeploySelectiveCells(
        FabricClient client, WorkItem item, string reference, IReadOnlyList<int> cellIndices, IReadOnlyDictionary<string, string>? guidMap)
    {
        var target = item.Target!;
        var path = item.File!;
        var pathLabel = DisplayFormat.FormatLocalPath(path);
        var cellsLabel = NotebookCells.FormatCellIndices(cellIndices);

        JsonObject definition;
        var remapSuffix = string.Empty;
        try
        {
            var localNotebook = NotebookDefinition.ReadIpynb(path);
            var remoteNotebook = NotebookDefinition.IpynbFromDefinition(
                GetNotebookDefinition(client, target.WorkspaceId, target.ItemId!, NotebookFormat.Ipynb));
            var merged = NotebookCells.MergeNotebookCells(remoteNotebook, localNotebook, cellIndices);
            definition = NotebookDefinition.PackIpynbObject(merged);
            if (guidMap is { Count: > 0 })
            {
                (definition, var replaced) = GuidMap.ApplyToDefinition(definition, guidMap);
                remapSuffix = $" (remapped {replaced} GUID(s))";
            }
        }
        catch (Exception exc) when (exc is NotebookDefinitionException or CellSelectionException or GuidMapException or FabricApiException)
        {
            return new OpResult(false, $"cell update failed {reference} from {pathLabel}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        try
        {
            UpdateNotebookDefinition(client, target.WorkspaceId, target.ItemId!, definition, updateMetadata: false);
        }
        catch (FabricApiException exc)
        {
            return new OpResult(false, $"cell update failed {reference} from {pathLabel}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(
            true, $"updated cells [{cellsLabel}] in {reference} from {pathLabel}{remapSuffix}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>POST getDefinition and return the definition object (parts/format).</summary>
    public static JsonObject GetNotebookDefinition(FabricClient client, string workspaceId, string notebookId, NotebookFormat format)
    {
        var result = client.Request(
            HttpMethod.Post,
            $"/workspaces/{workspaceId}/notebooks/{notebookId}/getDefinition",
            new Dictionary<string, string> { ["format"] = NotebookDefinition.FormatForApi(format) });
        var definition = ExtractDefinition(result);
        if (definition["format"] is null)
        {
            definition = (JsonObject)definition.DeepClone();
            definition["format"] = NotebookDefinition.FormatForApi(format);
        }

        return definition;
    }

    /// <summary>POST /items to create a Notebook with a definition.</summary>
    public static JsonObject CreateNotebook(FabricClient client, string workspaceId, string displayName, JsonObject definition)
    {
        var payload = new JsonObject
        {
            ["displayName"] = displayName,
            ["type"] = "Notebook",
            ["definition"] = definition.DeepClone(),
        };
        return client.Request(HttpMethod.Post, $"/workspaces/{workspaceId}/items", json: payload) as JsonObject
            ?? throw new FabricApiException("Create notebook returned an empty response");
    }

    /// <summary>POST updateDefinition for an existing notebook.</summary>
    public static JsonNode? UpdateNotebookDefinition(
        FabricClient client, string workspaceId, string notebookId, JsonObject definition, bool updateMetadata = false) =>
        client.Request(
            HttpMethod.Post,
            $"/workspaces/{workspaceId}/notebooks/{notebookId}/updateDefinition",
            updateMetadata ? new Dictionary<string, string> { ["updateMetadata"] = "true" } : null,
            new JsonObject { ["definition"] = definition.DeepClone() });

    /// <summary>Soft-delete one remote notebook.</summary>
    public static OpResult DeleteNotebook(FabricClient client, WorkItem item, string? name = null)
    {
        if (item.Target?.ItemId is null)
        {
            return new OpResult(false, "delete requires workspace:artifact target");
        }

        var target = item.Target;
        var reference = DisplayFormat.FormatItemRef(name, target.ItemId);
        try
        {
            client.Request(HttpMethod.Delete, $"/workspaces/{target.WorkspaceId}/notebooks/{target.ItemId}");
        }
        catch (FabricApiException exc)
        {
            return new OpResult(false, $"delete failed {reference}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"deleted {reference}", target.WorkspaceId, target.ItemId);
    }

    public static List<OpResult> RunDownloadBatch(FabricClient client, IReadOnlyList<WorkItem> items)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<OpResult>();
        foreach (var item in items)
        {
            var label = ItemNames.StatusItemLabel(client, item.Target);
            progress.Advance(ActivityStatus.StatusDetail("notebook", "downloading", label));
            results.Add(DownloadNotebook(client, item, label));
        }

        return results;
    }

    public static List<OpResult> RunDeployBatch(
        FabricClient client,
        IReadOnlyList<WorkItem> items,
        IReadOnlyList<string?>? displayNames = null,
        IReadOnlyList<int>? cellIndices = null,
        IReadOnlyList<IReadOnlyDictionary<string, string>?>? guidMaps = null)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<OpResult>();
        var originCache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var name = displayNames is not null && index < displayNames.Count ? displayNames[index] : null;
            var guidMap = guidMaps is not null && index < guidMaps.Count ? guidMaps[index] : null;
            var target = item.Target;
            var label = ItemNames.StatusItemLabel(client, target, name);
            var action = target switch
            {
                { IsCreate: true } => "creating",
                not null when cellIndices is not null => $"updating cells [{NotebookCells.FormatCellIndices(cellIndices)}]",
                _ => "deploying",
            };
            progress.Advance(ActivityStatus.StatusDetail("notebook", action, label));
            results.Add(DeployNotebook(client, item, name, label, cellIndices, originCache, guidMap));
        }

        return results;
    }

    public static List<OpResult> RunDeleteBatch(FabricClient client, IReadOnlyList<WorkItem> items)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<OpResult>();
        foreach (var item in items)
        {
            var label = ItemNames.StatusItemLabel(client, item.Target);
            progress.Advance(ActivityStatus.StatusDetail("notebook", "deleting", label));
            results.Add(DeleteNotebook(client, item, label));
        }

        return results;
    }

    private static JsonObject ExtractDefinition(JsonNode? result)
    {
        if (result is not JsonObject obj)
        {
            throw new FabricApiException("Notebook definition response was empty");
        }

        if (obj["definition"] is JsonObject definition)
        {
            return definition;
        }

        if (obj.ContainsKey("parts"))
        {
            return obj;
        }

        throw new FabricApiException("Notebook definition response missing 'definition'", details: obj);
    }
}
