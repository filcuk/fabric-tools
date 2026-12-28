using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Kinds.SemanticModel;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.Report;

/// <summary>Compare remote report definitions to local folders or other remotes, plus the joined model (mirrors <c>report/compare.py</c>).</summary>
public static class ReportCompare
{
    /// <summary>
    /// Diff a target report against a local folder or another remote. Unless <paramref name="excludeModel"/>, also compares a
    /// packable local (or origin-bound) semantic model using the same bind resolution as download.
    /// </summary>
    public static List<CompareResult> Compare(
        FabricClient client,
        WorkItem item,
        bool excludeModel = false,
        bool silent = false,
        PowerBiClient? powerBi = null,
        Func<PowerBiClient>? makePowerBi = null,
        BatchProgress? progress = null,
        Dictionary<string, JsonObject>? cache = null)
    {
        if (item.Target?.ItemId is null)
        {
            return [new CompareResult(false, false, "compare", Error: "compare requires workspace:artifact target")];
        }

        var target = item.Target;
        if (item.File is null && item.Origin is null)
        {
            return [new CompareResult(false, false, "compare", Error: "compare requires a local path or remote --origin", TargetRef: target.Label())];
        }

        if (item.File is not null && item.Origin is not null)
        {
            return [new CompareResult(false, false, "compare", Error: "compare cannot mix a local path and a remote --origin", TargetRef: target.Label())];
        }

        if (item.File is not null && ReportDefinition.IsPbix(item.File))
        {
            return
            [
                new CompareResult(
                    false,
                    false,
                    PyPath.Normalize(item.File),
                    Error: "compare does not support .pbix (use a *.Report folder or remote --origin)",
                    LocalName: PyPath.Name(item.File),
                    TargetRef: target.Label()),
            ];
        }

        makePowerBi ??= ReportOps.DefaultPowerBi;
        cache ??= new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var name = ItemNames.ItemDisplayName(client, target);
        if (progress is not null && !excludeModel)
        {
            ActivityStatus.Update(ActivityStatus.StatusDetail("report", "checking", name));
        }

        var (willJoinModel, warnDetail) = JoinPreflight(client, item, excludeModel, powerBi, makePowerBi, cache);
        if (willJoinModel)
        {
            progress?.PlanExtra(1);
            if (warnDetail is not null && !silent)
            {
                ActivityStatus.WarnAside(ReportOps.JoinedModelAsideText(warnDetail));
            }
        }

        progress?.Advance(ActivityStatus.StatusDetail("report", "comparing", name));

        if (item.Origin is not null)
        {
            JsonObject? originDef = null;
            JsonObject? targetDef = null;
            if (item.Origin.ItemId is not null)
            {
                try
                {
                    originDef = ReportOps.GetCachedDefinition(client, item.Origin.WorkspaceId, item.Origin.ItemId, cache);
                    targetDef = ReportOps.GetCachedDefinition(client, target.WorkspaceId, target.ItemId, cache);
                }
                catch (Exception exc) when (exc is FabricApiException or ReportDefinitionException)
                {
                    // OriginToTarget fetches again and reports the error.
                }
            }

            var (originResult, fetchedOrigin, fetchedTarget) = OriginToTarget(client, item, originDef, targetDef);
            var results = new List<CompareResult> { originResult };
            if (!excludeModel && originResult is { Ok: true, Error: null })
            {
                results.AddRange(JoinedOriginModelResults(
                    client, item, results, fetchedOrigin, fetchedTarget, powerBi, makePowerBi, progress, silent, willJoinModel));
            }
            else if (willJoinModel)
            {
                progress?.SkipPlanned();
            }

            return results;
        }

        cache.TryGetValue($"{target.WorkspaceId}:{target.ItemId}", out var remoteDef);
        var (fileResult, remoteDefinition) = FileToTarget(client, item, remoteDef);
        var fileResults = new List<CompareResult> { fileResult };
        if (!excludeModel && fileResult is { Ok: true, Error: null })
        {
            fileResults.AddRange(JoinedFileModelResults(
                client, item, fileResults, remoteDefinition, powerBi, makePowerBi, progress, silent, willJoinModel));
        }
        else if (willJoinModel)
        {
            progress?.SkipPlanned();
        }

        return fileResults;
    }

    /// <summary>Compare loop with a shared Power BI client (unless excludeModel) and definition cache.</summary>
    public static List<CompareResult> RunCompareBatch(
        FabricClient client,
        IReadOnlyList<WorkItem> items,
        bool excludeModel = false,
        bool silent = false,
        PowerBiClient? powerBi = null,
        Func<PowerBiClient>? makePowerBi = null)
    {
        makePowerBi ??= ReportOps.DefaultPowerBi;
        var cache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var total = items.Count(i => i.Target?.ItemId is not null && (i.File is null) != (i.Origin is null)
            && !(i.File is not null && ReportDefinition.IsPbix(i.File)));
        var progress = new BatchProgress(total);
        var owned = powerBi is null && !excludeModel ? makePowerBi() : null;
        try
        {
            owned?.EnsureAuthenticated();
            var pbi = powerBi ?? owned;
            var results = new List<CompareResult>();
            foreach (var item in items)
            {
                results.AddRange(Compare(client, item, excludeModel, silent, pbi, makePowerBi, progress, cache));
            }

            return results;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static (bool Join, string? Detail) JoinPreflight(
        FabricClient client, WorkItem item, bool excludeModel, PowerBiClient? powerBi, Func<PowerBiClient> makePowerBi, Dictionary<string, JsonObject> cache)
    {
        var target = item.Target!;
        if (excludeModel)
        {
            return (false, null);
        }

        if (item.File is not null)
        {
            if (SafePackableModel(item.File) is null)
            {
                return (false, null);
            }

            var modelId = ReportOps.PreflightBoundModelId(client, target.WorkspaceId, target.ItemId!, false, powerBi, makePowerBi, cache);
            return modelId is null ? (false, null) : (true, Detail(client, target.WorkspaceId, modelId));
        }

        if (item.Origin?.ItemId is null)
        {
            return (false, null);
        }

        JsonObject originDef;
        JsonObject targetDef;
        try
        {
            originDef = ReportOps.GetCachedDefinition(client, item.Origin.WorkspaceId, item.Origin.ItemId, cache);
            targetDef = ReportOps.GetCachedDefinition(client, target.WorkspaceId, target.ItemId!, cache);
        }
        catch (Exception exc) when (exc is FabricApiException or ReportDefinitionException)
        {
            return (false, null);
        }

        var originModel = ReportOps.ResolveBoundModelId(item.Origin.WorkspaceId, item.Origin.ItemId, originDef, powerBi, makePowerBi);
        var targetModel = ReportOps.ResolveBoundModelId(target.WorkspaceId, target.ItemId!, targetDef, powerBi, makePowerBi);
        return originModel is null || targetModel is null ? (false, null) : (true, Detail(client, target.WorkspaceId, targetModel));
    }

    private static string Detail(FabricClient client, string workspaceId, string modelId) =>
        $"Also comparing connected semantic model '{ItemNames.ItemDisplayName(client, new Target(workspaceId, modelId))}' ({workspaceId}:{modelId})";

    private static (CompareResult Result, JsonObject? Remote) FileToTarget(FabricClient client, WorkItem item, JsonObject? remoteDefinition)
    {
        var target = item.Target!;
        var localPath = PyPath.Normalize(item.File!);
        var localName = PyPath.Name(localPath);
        var targetRef = target.Label();
        Dictionary<string, byte[]> localPayloads;
        try
        {
            ReportDefinition.ValidateLocal(localPath);
            localPayloads = ReportDefinition.FolderPayloads(localPath);
        }
        catch (ReportDefinitionException exc)
        {
            return (new CompareResult(false, false, localPath, Error: exc.Message, LocalName: localName, TargetRef: targetRef), null);
        }

        var remoteName = ItemNames.ItemDisplayName(client, target);
        var workspace = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
        var header = $"remote {remoteName} in {workspace}  vs  local `{localPath}`";
        Dictionary<string, byte[]> remotePayloads;
        try
        {
            remoteDefinition ??= ReportOps.GetDefinition(client, target.WorkspaceId, target.ItemId!);
            remotePayloads = ReportDefinition.PartPayloads(remoteDefinition);
        }
        catch (Exception exc) when (exc is FabricApiException or ReportDefinitionException)
        {
            return (new CompareResult(
                false, false, header, Error: $"failed to fetch remote definition: {exc.Message}",
                RemoteName: remoteName, LocalName: localName, TargetRef: targetRef), null);
        }

        var remoteText = ReportDefinition.PayloadsToDiffText(remotePayloads);
        var localText = ReportDefinition.PayloadsToDiffText(ReportDefinition.AlignLocalBindForDiff(localPayloads, remotePayloads));
        return (TextCompare.DiffTexts(header, remoteText, localText, $"remote:{targetRef}", $"local:{localPath}", remoteName, localName, targetRef), remoteDefinition);
    }

    private static (CompareResult Result, JsonObject? Origin, JsonObject? Target) OriginToTarget(
        FabricClient client, WorkItem item, JsonObject? originDefinition, JsonObject? targetDefinition)
    {
        var target = item.Target!;
        var origin = item.Origin!;
        var remoteName = ItemNames.ItemDisplayName(client, target);
        var localName = ItemNames.ItemDisplayName(client, origin);
        var targetRef = target.Label();
        var originWs = ItemNames.ResolveWorkspaceName(client, origin.WorkspaceId);
        var targetWs = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
        var header = $"origin {localName} in {originWs}  vs  target {remoteName} in {targetWs}";
        string originText;
        string targetText;
        try
        {
            originDefinition ??= ReportOps.GetDefinition(client, origin.WorkspaceId, origin.ItemId!);
            targetDefinition ??= ReportOps.GetDefinition(client, target.WorkspaceId, target.ItemId!);
            originText = ReportDefinition.DefinitionToDiffText(originDefinition);
            targetText = ReportDefinition.DefinitionToDiffText(targetDefinition);
        }
        catch (Exception exc) when (exc is FabricApiException or ReportDefinitionException)
        {
            return (new CompareResult(
                false, false, header, Error: $"failed to fetch remote definition: {exc.Message}",
                RemoteName: remoteName, LocalName: localName, TargetRef: targetRef), null, null);
        }

        return (TextCompare.DiffTexts(
            header, targetText, originText, $"target:{targetRef}", $"origin:{origin.Label()}", remoteName, localName, targetRef),
            originDefinition,
            targetDefinition);
    }

    private static List<CompareResult> JoinedFileModelResults(
        FabricClient client,
        WorkItem item,
        List<CompareResult> results,
        JsonObject? remoteDefinition,
        PowerBiClient? powerBi,
        Func<PowerBiClient> makePowerBi,
        BatchProgress? progress,
        bool silent,
        bool plannedModelStep)
    {
        var target = item.Target!;
        var modelPath = SafePackableModel(item.File!);
        if (modelPath is null)
        {
            if (!silent)
            {
                ActivityStatus.ClearAside();
            }

            return [];
        }

        var modelId = ReportOps.ResolveBoundModelId(target.WorkspaceId, target.ItemId!, remoteDefinition, powerBi, makePowerBi);
        if (modelId is null)
        {
            AddMessage(
                results,
                $"local packable model present at {modelPath}; semantic model not compared (thin/live-connect or unbound — use semantic-model compare if needed)");
            if (!silent)
            {
                ActivityStatus.ClearAside();
            }

            if (plannedModelStep)
            {
                progress?.SkipPlanned();
            }

            return [];
        }

        var modelTarget = new Target(target.WorkspaceId, modelId);
        progress?.Advance(ActivityStatus.StatusDetail("semantic-model", "comparing", ItemNames.ItemDisplayName(client, modelTarget)));
        return [SemanticModelOps.Compare(client, new WorkItem(modelTarget, modelPath))];
    }

    private static List<CompareResult> JoinedOriginModelResults(
        FabricClient client,
        WorkItem item,
        List<CompareResult> results,
        JsonObject? originDefinition,
        JsonObject? targetDefinition,
        PowerBiClient? powerBi,
        Func<PowerBiClient> makePowerBi,
        BatchProgress? progress,
        bool silent,
        bool plannedModelStep)
    {
        var target = item.Target!;
        var origin = item.Origin!;
        var originModel = ReportOps.ResolveBoundModelId(origin.WorkspaceId, origin.ItemId!, originDefinition, powerBi, makePowerBi);
        var targetModel = ReportOps.ResolveBoundModelId(target.WorkspaceId, target.ItemId!, targetDefinition, powerBi, makePowerBi);
        if (originModel is null || targetModel is null)
        {
            if (originModel is not null || targetModel is not null)
            {
                AddMessage(
                    results,
                    "joined semantic model not compared (one side is thin/live-connect or unbound — use semantic-model compare if needed)");
            }

            if (!silent)
            {
                ActivityStatus.ClearAside();
            }

            if (plannedModelStep)
            {
                progress?.SkipPlanned();
            }

            return [];
        }

        var modelTarget = new Target(target.WorkspaceId, targetModel);
        progress?.Advance(ActivityStatus.StatusDetail("semantic-model", "comparing", ItemNames.ItemDisplayName(client, modelTarget)));
        return [SemanticModelOps.Compare(client, new WorkItem(modelTarget, null, new Target(origin.WorkspaceId, originModel)))];
    }

    /// <summary>
    /// Packable local model, or null when the folder is invalid (Python raises here; the report compare step then reports the
    /// local error instead of crashing).
    /// </summary>
    private static string? SafePackableModel(string path)
    {
        try
        {
            return ReportDefinition.PackableLocalModel(path);
        }
        catch (ReportDefinitionException)
        {
            return null;
        }
    }

    /// <summary>Append a note to the report result (the first entry).</summary>
    private static void AddMessage(List<CompareResult> results, string message) =>
        results[0] = results[0] with { Messages = [.. results[0].Messages ?? [], message] };
}
