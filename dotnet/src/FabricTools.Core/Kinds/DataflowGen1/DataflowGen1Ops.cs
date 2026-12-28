using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.DataflowGen1;

/// <summary>Dataflow Gen1 download / create / delete via Power BI (mirrors <c>dataflow_gen1/ops.py</c>; no overwrite).</summary>
public static class DataflowGen1Ops
{
    public static readonly PowerBiItemKind Kind = new()
    {
        Label = "dataflow-gen1",
        DefaultName = DataflowGen1Definition.DefaultName,
        Extension = DataflowGen1Definition.Extension,
        LocalDescription = "model.json",
        GetMeta = (client, target) => client.GetDataflow(target.WorkspaceId, target.ItemId!),
        EnsurePath = DataflowGen1Definition.EnsureModelPath,
        NameFromPath = PyPath.Name,
        LocalText = path => DataflowGen1Definition.ToDiffText(DataflowGen1Definition.LoadModel(path)),
        RemoteText = (client, target) => DataflowGen1Definition.ToDiffText(GetModel(client, target, target.Label())),
        IsDefinitionError = exc => exc is DataflowGen1DefinitionException,
    };

    public static OpResult Download(PowerBiClient client, WorkItem item)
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
        var reference = DisplayFormat.FormatItemRef(null, target.ItemId);
        string written;
        try
        {
            var model = GetModel(client, target, reference);
            reference = DisplayFormat.FormatItemRef(DataflowGen1Definition.DisplayNameFromModel(model), target.ItemId);
            written = DataflowGen1Definition.WriteModel(model, item.File);
        }
        catch (Exception exc) when (exc is PowerBiApiException or DataflowGen1DefinitionException or IOException or UnauthorizedAccessException)
        {
            return new OpResult(
                false,
                $"download failed {reference} -> {DisplayFormat.FormatLocalPath(item.File)}: {exc.Message}",
                target.WorkspaceId,
                target.ItemId);
        }

        return new OpResult(true, $"downloaded {reference} -> {DisplayFormat.FormatLocalPath(written)}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>
    /// Create one dataflow from a local model or an origin. An empty <paramref name="displayName"/> means none was given, so
    /// the model keeps its name (Python rejects it, which breaks origin deploy without <c>--name</c>; see BREAKING.md).
    /// </summary>
    public static OpResult Deploy(
        PowerBiClient client, WorkItem item, string? displayName = null, Dictionary<string, JsonObject>? originCache = null)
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
        if (!target.IsCreate)
        {
            return new OpResult(
                false,
                $"dataflow-gen1 deploy supports create only (got artifact target {DisplayFormat.FormatItemRef(null, target.ItemId)}; "
                + "use delete + create, or fabric-tools dataflow for Gen2 overwrite)",
                target.WorkspaceId,
                target.ItemId);
        }

        var workspaceId = target.WorkspaceId;
        string name;
        string sourceLabel;
        JsonObject import;
        try
        {
            (var model, sourceLabel) = ResolveSource(client, item, originCache);
            var prepared = DataflowGen1Definition.PrepareForImport(model, string.IsNullOrEmpty(displayName) ? null : displayName);
            name = DataflowGen1Definition.DisplayNameFromModel(prepared);
            import = client.CreateDataflowFromModel(workspaceId, DataflowGen1Definition.ToBytes(prepared), "Abort");
        }
        catch (Exception exc) when (exc is PowerBiApiException or DataflowGen1DefinitionException)
        {
            return new OpResult(false, $"create failed in workspace {DisplayFormat.FormatGuid(workspaceId)}: {exc.Message}", workspaceId);
        }

        var itemId = PowerBiClient.DataflowIdFromImport(import) ?? CreatedIdByName(client, workspaceId, name);
        return itemId is null
            ? new OpResult(
                true,
                $"created {name} in workspace {DisplayFormat.FormatGuid(workspaceId)} from {sourceLabel} (id unknown — check workspace)",
                workspaceId)
            : new OpResult(true, $"created {DisplayFormat.FormatItemRef(name, itemId)} from {sourceLabel}", workspaceId, itemId);
    }

    public static OpResult Delete(PowerBiClient client, WorkItem item, string? name = null)
    {
        if (item.Target?.ItemId is null)
        {
            return new OpResult(false, "delete requires workspace:artifact target");
        }

        var target = item.Target;
        var reference = DisplayFormat.FormatItemRef(name, target.ItemId);
        try
        {
            client.DeleteDataflow(target.WorkspaceId, target.ItemId);
        }
        catch (PowerBiApiException exc)
        {
            return new OpResult(false, $"delete failed {reference}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"deleted {reference}", target.WorkspaceId, target.ItemId);
    }

    public static List<OpResult> RunDownloadBatch(PowerBiClient client, IReadOnlyList<WorkItem> items) =>
        RunBatch(client, items, "downloading", null, (item, _) => Download(client, item));

    public static List<OpResult> RunDeployBatch(PowerBiClient client, IReadOnlyList<WorkItem> items, IReadOnlyList<string>? displayNames = null)
    {
        var originCache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        return RunBatch(client, items, "creating", displayNames, (item, name) => Deploy(client, item, name, originCache));
    }

    public static List<OpResult> RunDeleteBatch(PowerBiClient client, IReadOnlyList<WorkItem> items) =>
        RunBatch(client, items, "deleting", null, (item, label) => Delete(client, item, label));

    /// <summary>Run each item with its spinner label: the given name for create targets, else the remote name.</summary>
    private static List<OpResult> RunBatch(
        PowerBiClient client, IReadOnlyList<WorkItem> items, string verb, IReadOnlyList<string>? names, Func<WorkItem, string?, OpResult> run)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<OpResult>();
        for (var index = 0; index < items.Count; index++)
        {
            var name = names is not null && index < names.Count ? names[index] : null;
            var label = PowerBiNames.StatusName(client, Kind, items[index].Target, name);
            progress.Advance(ActivityStatus.StatusDetail(Kind.Label, verb, label));
            results.Add(run(items[index], label));
        }

        return results;
    }

    private static JsonObject GetModel(PowerBiClient client, Target target, string label) =>
        DataflowGen1Definition.ValidateModel(client.GetDataflowDefinition(target.WorkspaceId, target.ItemId!), label);

    private static (JsonObject Model, string Label) ResolveSource(PowerBiClient client, WorkItem item, Dictionary<string, JsonObject>? originCache)
    {
        if (item.File is not null)
        {
            return (DataflowGen1Definition.LoadModel(item.File), DisplayFormat.FormatLocalPath(item.File));
        }

        var origin = item.Origin!;
        var key = origin.Label();
        if (originCache is null || !originCache.TryGetValue(key, out var model))
        {
            model = GetModel(client, origin, $"origin {DisplayFormat.FormatItemRef(null, origin.ItemId)}");
            originCache?.Add(key, model);
        }

        return (model, $"origin {DisplayFormat.FormatItemRef(DataflowGen1Definition.DisplayNameFromModel(model), origin.ItemId)}");
    }

    /// <summary>Id of the only dataflow called <paramref name="name"/>, for imports that return no dataflow.</summary>
    private static string? CreatedIdByName(PowerBiClient client, string workspaceId, string name)
    {
        try
        {
            var matches = client.ListDataflows(workspaceId).Where(d => d.Str("name") == name).ToList();
            return matches.Count == 1 ? matches[0].Text("objectId") ?? matches[0].Text("id") : null;
        }
        catch (PowerBiApiException)
        {
            return null;
        }
    }
}
