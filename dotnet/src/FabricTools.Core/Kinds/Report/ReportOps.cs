using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Display;
using FabricTools.Kinds.SemanticModel;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.Report;

/// <summary>Report download / create / overwrite / delete: Fabric folders plus Power BI <c>.pbix</c> (mirrors <c>report/ops.py</c>).</summary>
public static class ReportOps
{
    public static readonly FabricItemKind Kind = new("Report", "reports", "report", "Report", "report", "report(s)", "Report");

    /// <summary>Default Power BI client factory (env endpoints / auth).</summary>
    public static PowerBiClient DefaultPowerBi() => new();

    public static JsonObject GetDefinition(FabricClient client, string workspaceId, string reportId) =>
        FabricItemApi.GetDefinition(client, Kind, workspaceId, reportId);

    /// <summary>Definition for <paramref name="reportId"/> from <paramref name="cache"/>, fetching it once.</summary>
    public static JsonObject GetCachedDefinition(FabricClient client, string workspaceId, string reportId, Dictionary<string, JsonObject> cache)
    {
        var key = $"{workspaceId}:{reportId}";
        if (!cache.TryGetValue(key, out var definition))
        {
            definition = GetDefinition(client, workspaceId, reportId);
            cache[key] = definition;
        }

        return definition;
    }

    /// <summary>
    /// Bound semantic model id while the spinner still says <c>checking</c>: cached definition → Power BI <c>datasetId</c> →
    /// Fabric <c>getDefinition</c> (cached for the later download / compare).
    /// </summary>
    public static string? PreflightBoundModelId(
        FabricClient client,
        string workspaceId,
        string reportId,
        bool excludeModel,
        PowerBiClient? powerBi,
        Func<PowerBiClient> makePowerBi,
        Dictionary<string, JsonObject> cache)
    {
        if (excludeModel)
        {
            return null;
        }

        if (cache.TryGetValue($"{workspaceId}:{reportId}", out var cached))
        {
            return ResolveBoundModelId(workspaceId, reportId, cached, powerBi, makePowerBi);
        }

        if (ResolveBoundModelId(workspaceId, reportId, null, powerBi, makePowerBi) is { } early)
        {
            return early;
        }

        JsonObject definition;
        try
        {
            definition = GetCachedDefinition(client, workspaceId, reportId, cache);
        }
        catch (Exception exc) when (exc is FabricApiException or ReportDefinitionException)
        {
            return null;
        }

        return ResolveBoundModelId(workspaceId, reportId, definition, powerBi, makePowerBi);
    }

    /// <summary>
    /// Bound model id from the definition's <c>byConnection</c> (null for <c>byPath</c>), else Power BI <c>datasetId</c>
    /// (best-effort; failures give null).
    /// </summary>
    public static string? ResolveBoundModelId(
        string workspaceId, string reportId, JsonObject? definition, PowerBiClient? powerBi, Func<PowerBiClient> makePowerBi)
    {
        if (definition is not null)
        {
            try
            {
                if (ReportDefinition.PartPayloads(definition).TryGetValue(ReportDefinition.PbirPart, out var raw) && raw.Length > 0
                    && JsonNode.Parse(PyText.DecodeUtf8Sig(raw)) is JsonObject pbir)
                {
                    var reference = ReportDefinition.ParseDatasetReference(pbir);
                    if (reference.SemanticModelId is { } id)
                    {
                        return id;
                    }

                    if (reference.Kind == DatasetReference.ByPathKind)
                    {
                        return null;
                    }
                }
            }
            catch (Exception exc) when (exc is ReportDefinitionException or JsonException or DecoderFallbackException)
            {
                // Fall through to the Power BI lookup.
            }
        }

        if (reportId.Length == 0)
        {
            return null;
        }

        try
        {
            return WithPowerBi(powerBi, makePowerBi, pbi => pbi.GetReport(workspaceId, reportId).Text("datasetId"));
        }
#pragma warning disable CA1031 // Best-effort join (Python catches Exception).
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>Download one report (folder or <c>.pbix</c>); joins the bound model when packable unless <paramref name="excludeModel"/>.</summary>
    public static OpResult Download(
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
            return new OpResult(false, "download requires workspace:artifact target");
        }

        if (item.File is null)
        {
            return new OpResult(false, "download requires a local --target path");
        }

        makePowerBi ??= DefaultPowerBi;
        var target = item.Target;
        var reportId = target.ItemId;
        var dest = item.File;
        cache ??= new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        if (ReportDefinition.IsPbix(dest))
        {
            var pbixLabel = ItemNames.StatusItemLabel(client, target);
            progress?.Advance(ActivityStatus.StatusDetail("report", "downloading", pbixLabel));
            return DownloadPbix(item, excludeModel, powerBi, makePowerBi, pbixLabel);
        }

        var reportLabel = ItemNames.StatusItemLabel(client, target);
        var reference = DisplayFormat.FormatItemRef(reportLabel, reportId);
        string? modelId = null;
        var plannedModelStep = false;

        // Check the bind while the spinner still says `checking`; only then show the download status.
        if (!excludeModel)
        {
            if (progress is not null)
            {
                ActivityStatus.Update(ActivityStatus.StatusDetail("report", "checking", reportLabel));
            }

            modelId = PreflightBoundModelId(client, target.WorkspaceId, reportId, false, powerBi, makePowerBi, cache);
            if (modelId is not null)
            {
                plannedModelStep = true;
                progress?.PlanExtra(1);
                if (!silent)
                {
                    WarnConnectedModelDownload(client, target.WorkspaceId, modelId);
                }
            }
        }

        progress?.Advance(ActivityStatus.StatusDetail("report", "downloading", reportLabel));

        JsonObject definition;
        string written;
        try
        {
            dest = ReportDefinition.DetectPath(dest);
            definition = GetCachedDefinition(client, target.WorkspaceId, reportId, cache);
            written = ReportDefinition.UnpackDefinition(definition, dest);
        }
        catch (Exception exc) when (exc is FabricApiException or ReportDefinitionException or IOException or UnauthorizedAccessException)
        {
            if (plannedModelStep)
            {
                progress?.SkipPlanned();
            }

            return new OpResult(
                false, $"download failed {reference} -> {DisplayFormat.FormatLocalPath(dest)}: {exc.Message}", target.WorkspaceId, reportId);
        }

        var messages = new List<string> { $"downloaded report {reference} -> {DisplayFormat.FormatLocalPath(written)}" };
        if (!excludeModel)
        {
            // The definition is authoritative once fetched (byPath → no model download).
            var resolved = ResolveBoundModelId(target.WorkspaceId, reportId, definition, powerBi, makePowerBi);
            if (resolved is not null && modelId is null)
            {
                modelId = resolved;
                progress?.PlanExtra(1);
                if (!silent)
                {
                    WarnConnectedModelDownload(client, target.WorkspaceId, modelId);
                }
            }
            else if (resolved is not null && modelId != resolved)
            {
                modelId = resolved;
                if (!silent)
                {
                    WarnConnectedModelDownload(client, target.WorkspaceId, modelId);
                }
            }
            else if (resolved is null)
            {
                if (plannedModelStep)
                {
                    progress?.SkipPlanned();
                }

                modelId = null;
                if (!silent)
                {
                    ActivityStatus.ClearAside();
                }

                messages.Add("report downloaded; semantic model not included (thin/live-connect or unbound — use semantic-model download if needed)");
            }

            if (modelId is not null)
            {
                var modelLabel = ItemNames.StatusItemLabelForId(client, target.WorkspaceId, modelId);
                var modelRef = DisplayFormat.FormatItemRef(modelLabel, modelId);
                progress?.Advance(ActivityStatus.StatusDetail("semantic-model", "downloading", modelLabel));
                var modelDest = PyPath.WithName(dest, $"{ReportDefinition.DisplayNameFromPath(dest)}.SemanticModel");
                string? modelWritten = null;
                try
                {
                    modelWritten = SemanticModelDefinition.UnpackDefinition(
                        SemanticModelOps.GetDefinition(client, target.WorkspaceId, modelId), modelDest);
                    messages.Add($"downloaded joined semantic model {modelRef} -> {DisplayFormat.FormatLocalPath(modelWritten)}");
                }
                catch (Exception exc) when (exc is FabricApiException or SemanticModelDefinitionException or IOException or UnauthorizedAccessException)
                {
                    messages.Add($"report downloaded; joined semantic model {modelRef} not included: {exc.Message}");
                    modelId = null;
                }

                if (modelWritten is not null)
                {
                    try
                    {
                        ReportDefinition.WritePbir(
                            written, ReportDefinition.RewriteToByPath(ReportDefinition.LoadPbir(written), $"../{PyPath.Name(modelWritten)}"));
                    }
                    catch (Exception exc) when (exc is ReportDefinitionException or IOException or UnauthorizedAccessException)
                    {
                        messages.Add($"definition.pbir not rebound to local model (byPath): {exc.Message}");
                    }
                }
            }
        }

        try
        {
            messages.Add($"wrote Power BI Desktop shortcut {DisplayFormat.FormatLocalPath(ReportDefinition.WritePbip(written))}");
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            messages.Add($"Power BI Desktop shortcut not written: {exc.Message}");
        }

        return new OpResult(true, string.Join('\n', messages), target.WorkspaceId, reportId) { SemanticModelId = modelId };
    }

    /// <summary>Create or overwrite one report from a local folder (joined model when packable), <c>.pbix</c>, or Fabric origin.</summary>
    public static OpResult Deploy(
        FabricClient client,
        WorkItem item,
        string? displayName = null,
        bool excludeModel = false,
        string? semanticModelId = null,
        Dictionary<string, JsonObject>? originCache = null,
        PowerBiClient? powerBi = null,
        Func<PowerBiClient>? makePowerBi = null,
        BatchProgress? progress = null)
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

        makePowerBi ??= DefaultPowerBi;
        var target = item.Target;
        var action = target.IsCreate ? "creating" : "deploying";
        if (item.File is not null && ReportDefinition.IsPbix(item.File))
        {
            progress?.Advance(ActivityStatus.StatusDetail("report", action, ItemNames.StatusItemLabel(client, target, displayName)));
            return DeployPbix(item, displayName, excludeModel, powerBi, makePowerBi);
        }

        if (item.File is not null)
        {
            LocalJoin join;
            try
            {
                join = ReportDefinition.ResolveLocalJoin(item.File);
            }
            catch (ReportDefinitionException exc)
            {
                progress?.SkipPlanned();
                return new OpResult(false, $"deploy source failed: {exc.Message}", target.WorkspaceId, target.ItemId);
            }

            if (excludeModel && join.ModelPath is not null)
            {
                progress?.SkipPlanned();
                return new OpResult(
                    false,
                    "report deploy --exclude-model cannot join a packable sibling semantic model; omit --exclude-model to deploy both, or remove the local model / use byConnection-only binding",
                    target.WorkspaceId,
                    target.ItemId);
            }

            if (!excludeModel && join.Reference.Kind == DatasetReference.ByPathKind && join.ModelPath is null)
            {
                progress?.SkipPlanned();
                return new OpResult(false, "report byPath does not resolve to a packable semantic model", target.WorkspaceId, target.ItemId);
            }

            if (!excludeModel && join.ModelPath is not null)
            {
                return DeployJoinedFolder(client, item, join.ModelPath, displayName, semanticModelId, makePowerBi, progress);
            }
        }

        var label = ItemNames.StatusItemLabel(client, target, displayName);
        progress?.Advance(ActivityStatus.StatusDetail("report", action, label));
        return DeployReportOnly(client, item, displayName, label, originCache, semanticModelId);
    }

    /// <summary>Soft-delete one remote report (its semantic model is left intact).</summary>
    public static OpResult Delete(FabricClient client, WorkItem item, string? name = null)
    {
        var result = FabricItemApi.Delete(client, Kind, item, name);
        return result.Ok
            ? result with { Message = $"deleted report {DisplayFormat.FormatItemRef(name, item.Target!.ItemId)} (semantic model left intact if any)" }
            : result;
    }

    /// <summary>Download loop: base total counts report steps; each item may plan an extra model step after its bind check.</summary>
    public static List<OpResult> RunDownloadBatch(
        FabricClient client,
        IReadOnlyList<WorkItem> items,
        bool excludeModel = false,
        bool silent = false,
        PowerBiClient? powerBi = null,
        Func<PowerBiClient>? makePowerBi = null)
    {
        makePowerBi ??= DefaultPowerBi;
        var cache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var progress = new BatchProgress(items.Count(i => i.Target?.ItemId is not null && i.File is not null));
        var owned = powerBi is null && !excludeModel ? makePowerBi() : null;
        try
        {
            owned?.EnsureAuthenticated();
            var pbi = powerBi ?? owned;
            return [.. items.Select(item => Download(client, item, excludeModel, silent, pbi, makePowerBi, progress, cache))];
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary>Deploy loop: joined local folders count two steps (model, then report).</summary>
    public static List<OpResult> RunDeployBatch(
        FabricClient client,
        IReadOnlyList<WorkItem> items,
        IReadOnlyList<string>? displayNames = null,
        bool excludeModel = false,
        IReadOnlyList<string?>? semanticModelIds = null,
        PowerBiClient? powerBi = null,
        Func<PowerBiClient>? makePowerBi = null)
    {
        var total = 0;
        foreach (var item in items)
        {
            if (item.Target is null || (item.File is null) == (item.Origin is null))
            {
                continue;
            }

            total += PlansDeployModelStep(item, excludeModel) ? 2 : 1;
        }

        var progress = new BatchProgress(total);
        var originCache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var results = new List<OpResult>();
        for (var index = 0; index < items.Count; index++)
        {
            var name = displayNames is not null && index < displayNames.Count ? displayNames[index] : null;
            var modelId = semanticModelIds is not null && index < semanticModelIds.Count ? semanticModelIds[index] : null;
            results.Add(Deploy(client, items[index], name, excludeModel, modelId, originCache, powerBi, makePowerBi, progress));
        }

        return results;
    }

    public static List<OpResult> RunDeleteBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricItemApi.RunBatch(client, Kind, items, "deleting", (item, label) => Delete(client, item, label));

    /// <summary>Warning body for joined report download / compare: <paramref name="detail"/> then the <c>--exclude-model</c> hint.</summary>
    public static string JoinedModelAsideText(string detail)
    {
        var text = detail.EndsWith('.') || detail.EndsWith('!') || detail.EndsWith('?') ? detail : detail + ".";
        return $"{text} Use --exclude-model / -e for report only.";
    }

    /// <summary>Run <paramref name="work"/> with the shared client, or a fresh authenticated one that is disposed after.</summary>
    internal static T WithPowerBi<T>(PowerBiClient? shared, Func<PowerBiClient> make, Func<PowerBiClient, T> work)
    {
        if (shared is not null)
        {
            return work(shared);
        }

        using var pbi = make();
        pbi.EnsureAuthenticated();
        return work(pbi);
    }

    private static bool PlansDeployModelStep(WorkItem item, bool excludeModel)
    {
        if (excludeModel || item.File is null || ReportDefinition.IsPbix(item.File))
        {
            return false;
        }

        try
        {
            return ReportDefinition.ResolveLocalJoin(item.File).ModelPath is not null;
        }
        catch (ReportDefinitionException)
        {
            return false;
        }
    }

    private static OpResult DeployReportOnly(
        FabricClient client, WorkItem item, string? displayName, string? targetName, Dictionary<string, JsonObject>? originCache, string? bindModelId)
    {
        var target = item.Target!;
        var reference = DisplayFormat.FormatItemRef(targetName, target.ItemId);
        JsonObject definition;
        string sourceLabel;
        try
        {
            (definition, sourceLabel) = ResolveSource(client, item, originCache, bindModelId);
        }
        catch (Exception exc) when (exc is FabricApiException or ReportDefinitionException)
        {
            return new OpResult(false, $"deploy source failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        if (target.IsCreate)
        {
            var name = !string.IsNullOrEmpty(displayName) ? displayName
                : item.File is not null ? ReportDefinition.DisplayNameFromPath(item.File)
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
                true, $"created report {DisplayFormat.FormatItemRef(name, itemId)} from {sourceLabel}", target.WorkspaceId, itemId.Length > 0 ? itemId : null);
        }

        try
        {
            FabricItemApi.UpdateDefinition(
                client, Kind, target.WorkspaceId, target.ItemId!, definition, ReportDefinition.DefinitionHasPlatform(definition));
        }
        catch (FabricApiException exc)
        {
            return new OpResult(false, $"overwrite failed {reference} from {sourceLabel}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"updated report {reference} from {sourceLabel}", target.WorkspaceId, target.ItemId);
    }

    private static OpResult DeployJoinedFolder(
        FabricClient client,
        WorkItem item,
        string modelPath,
        string? displayName,
        string? semanticModelId,
        Func<PowerBiClient> makePowerBi,
        BatchProgress? progress)
    {
        var target = item.Target!;
        var file = item.File!;
        var reportName = !string.IsNullOrEmpty(displayName) ? displayName : ReportDefinition.DisplayNameFromPath(file);
        var modelName = SemanticModelDefinition.DisplayNameFromPath(modelPath);
        var action = target.IsCreate ? "creating" : "deploying";

        JsonObject modelDefinition;
        try
        {
            modelDefinition = SemanticModelDefinition.PackDefinition(modelPath);
        }
        catch (Exception exc) when (exc is SemanticModelDefinitionException or IOException or UnauthorizedAccessException)
        {
            progress?.SkipPlanned();
            progress?.SkipPlanned();
            return new OpResult(false, $"joined semantic model pack failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        var modelId = semanticModelId;
        var messages = new List<string>();
        var progressAtEntry = progress?.Current ?? 0;
        try
        {
            if (target.IsCreate)
            {
                progress?.Advance(ActivityStatus.StatusDetail("semantic-model", action, modelName));
                var createdModel = FabricItemApi.Create(client, SemanticModelOps.Kind, target.WorkspaceId, modelName, modelDefinition);
                modelId = ItemNames.Truthy(createdModel["id"]) ?? string.Empty;
                messages.Add($"created semantic model {DisplayFormat.FormatItemRef(modelName, modelId)}");
            }
            else
            {
                if (string.IsNullOrEmpty(modelId))
                {
                    modelId = ResolveBoundModelId(target.WorkspaceId, target.ItemId ?? string.Empty, null, null, makePowerBi);
                }

                if (string.IsNullOrEmpty(modelId))
                {
                    progress?.SkipPlanned();
                    progress?.SkipPlanned();
                    return new OpResult(
                        false,
                        "joined overwrite requires the target report's bound semantic model id (could not resolve datasetId); pass it via manifest semanticModelId or deploy the model separately",
                        target.WorkspaceId,
                        target.ItemId);
                }

                var remoteModelName = ItemNames.StatusItemLabelForId(client, target.WorkspaceId, modelId);
                progress?.Advance(ActivityStatus.StatusDetail("semantic-model", action, remoteModelName));
                FabricItemApi.UpdateDefinition(
                    client, SemanticModelOps.Kind, target.WorkspaceId, modelId, modelDefinition, SemanticModelDefinition.DefinitionHasPlatform(modelDefinition));
                messages.Add($"updated semantic model {DisplayFormat.FormatItemRef(remoteModelName, modelId)}");
            }

            var pbir = ReportDefinition.RewriteToByConnection(ReportDefinition.LoadPbir(file), modelId);
            var reportDefinition = ReportDefinition.PackDefinition(file, pbir);
            var reportLabel = ItemNames.StatusItemLabel(client, target, reportName);
            progress?.Advance(ActivityStatus.StatusDetail("report", action, reportLabel));

            if (target.IsCreate)
            {
                var created = FabricItemApi.Create(client, Kind, target.WorkspaceId, reportName, reportDefinition);
                var reportId = ItemNames.Truthy(created["id"]) ?? string.Empty;
                messages.Add(
                    $"created report {DisplayFormat.FormatItemRef(reportName, reportId)} bound to semantic model {DisplayFormat.FormatGuid(modelId)}");
                return new OpResult(true, string.Join('\n', messages), target.WorkspaceId, reportId.Length > 0 ? reportId : null)
                {
                    SemanticModelId = modelId,
                };
            }

            FabricItemApi.UpdateDefinition(
                client, Kind, target.WorkspaceId, target.ItemId!, reportDefinition, ReportDefinition.DefinitionHasPlatform(reportDefinition));
            messages.Add(
                $"updated report {DisplayFormat.FormatItemRef(reportLabel, target.ItemId)} bound to semantic model {DisplayFormat.FormatGuid(modelId)}");
            return new OpResult(true, string.Join('\n', messages), target.WorkspaceId, target.ItemId) { SemanticModelId = modelId };
        }
        catch (Exception exc) when (exc is FabricApiException or ReportDefinitionException)
        {
            if (progress is not null)
            {
                var advanced = progress.Current - progressAtEntry;
                for (var i = 0; i < Math.Max(0, 2 - advanced); i++)
                {
                    progress.SkipPlanned();
                }
            }

            return new OpResult(false, $"joined deploy failed: {exc.Message}", target.WorkspaceId, target.ItemId) { SemanticModelId = modelId };
        }
    }

    private static void WarnConnectedModelDownload(FabricClient client, string workspaceId, string modelId)
    {
        var label = ItemNames.StatusItemLabelForId(client, workspaceId, modelId);
        ActivityStatus.WarnAside(JoinedModelAsideText($"Also downloading connected semantic model {DisplayFormat.FormatItemRef(label, modelId)}"));
    }

    private static OpResult DownloadPbix(WorkItem item, bool excludeModel, PowerBiClient? powerBi, Func<PowerBiClient> makePowerBi, string? name)
    {
        var target = item.Target!;
        var file = item.File!;
        var reference = DisplayFormat.FormatItemRef(name, target.ItemId);
        var fileLabel = DisplayFormat.FormatLocalPath(file);
        var downloadType = excludeModel ? "LiveConnect" : "IncludeModel";
        return WithPowerBi(powerBi, makePowerBi, pbi =>
        {
            byte[] payload;
            try
            {
                payload = pbi.ExportReport(target.WorkspaceId, target.ItemId!, downloadType);
            }
            catch (PowerBiApiException exc)
            {
                if (excludeModel)
                {
                    return new OpResult(false, $"PBIX download failed {reference}: {exc.Message}", target.WorkspaceId, target.ItemId);
                }

                try
                {
                    payload = pbi.ExportReport(target.WorkspaceId, target.ItemId!, "LiveConnect");
                }
                catch (PowerBiApiException liveExc)
                {
                    return new OpResult(
                        false,
                        $"PBIX download failed {reference}: IncludeModel ({exc.Message}); LiveConnect ({liveExc.Message})",
                        target.WorkspaceId,
                        target.ItemId);
                }

                WriteBytes(file, payload);
                return new OpResult(
                    true,
                    $"downloaded report {reference} -> {fileLabel} (LiveConnect only; model not included — thin/live-connect)",
                    target.WorkspaceId,
                    target.ItemId);
            }

            WriteBytes(file, payload);
            var note = excludeModel ? " (report only / LiveConnect)" : " (IncludeModel — report + semantic model)";
            return new OpResult(true, $"downloaded report {reference} -> {fileLabel}{note}", target.WorkspaceId, target.ItemId);
        });
    }

    private static OpResult DeployPbix(WorkItem item, string? displayName, bool excludeModel, PowerBiClient? powerBi, Func<PowerBiClient> makePowerBi)
    {
        var target = item.Target!;
        var file = item.File!;
        if (excludeModel)
        {
            return new OpResult(
                false,
                "report deploy --exclude-model cannot publish a thick .pbix (Import always replaces the embedded model with the report). Omit --exclude-model for full publish, use a *.Report folder, or use semantic-model deploy --exclude-report for skipReport",
                target.WorkspaceId,
                target.ItemId);
        }

        if (!File.Exists(file))
        {
            return new OpResult(false, $"PBIX file not found: {DisplayFormat.FormatLocalPath(file)}", target.WorkspaceId, target.ItemId);
        }

        var name = !string.IsNullOrEmpty(displayName) ? displayName : ReportDefinition.DisplayNameFromPath(file);
        var datasetDisplayName = name.EndsWith(".pbix", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.pbix";
        var nameConflict = target.IsCreate ? "Abort" : "CreateOrOverwrite";
        try
        {
            return WithPowerBi(powerBi, makePowerBi, pbi =>
            {
                var imported = pbi.ImportPbix(target.WorkspaceId, File.ReadAllBytes(file), datasetDisplayName, nameConflict, skipReport: false);
                var (reportId, datasetId) = PowerBiClient.ReportAndDatasetIdsFromImport(imported);
                if (!string.IsNullOrEmpty(target.ItemId) && !string.IsNullOrEmpty(reportId) && reportId != target.ItemId)
                {
                    return new OpResult(
                        false,
                        $"PBIX import succeeded but report id {DisplayFormat.FormatGuid(reportId)} does not match target {DisplayFormat.FormatGuid(target.ItemId)} (name-based overwrite safety check failed)",
                        target.WorkspaceId,
                        reportId)
                    {
                        SemanticModelId = datasetId,
                    };
                }

                var verb = target.IsCreate ? "created" : "updated";
                var reportRef = !string.IsNullOrEmpty(reportId) ? DisplayFormat.FormatItemRef(name, reportId) : name;
                var model = !string.IsNullOrEmpty(datasetId) ? DisplayFormat.FormatGuid(datasetId) : "?";
                return new OpResult(
                    true,
                    $"{verb} report {reportRef} from {DisplayFormat.FormatLocalPath(file)} (semantic model {model})",
                    target.WorkspaceId,
                    reportId)
                {
                    SemanticModelId = datasetId,
                };
            });
        }
        catch (Exception exc) when (exc is PowerBiApiException or IOException or UnauthorizedAccessException)
        {
            return new OpResult(false, $"PBIX deploy failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }
    }

    private static (JsonObject Definition, string Label) ResolveSource(
        FabricClient client, WorkItem item, Dictionary<string, JsonObject>? originCache, string? bindModelId)
    {
        if (item.File is not null)
        {
            ReportDefinition.ValidateLocal(item.File);
            JsonObject? pbirOverride = null;
            if (!string.IsNullOrEmpty(bindModelId))
            {
                pbirOverride = ReportDefinition.RewriteToByConnection(ReportDefinition.LoadPbir(item.File), bindModelId);
            }
            else if (ReportDefinition.ParseDatasetReference(ReportDefinition.LoadPbir(item.File)).Kind == DatasetReference.ByPathKind)
            {
                throw new ReportDefinitionException(
                    "report still uses byPath; omit --exclude-model to deploy the joined semantic model (rewrites to byConnection), or bind definition.pbir to byConnection first");
            }

            return (ReportDefinition.PackDefinition(item.File, pbirOverride), DisplayFormat.FormatLocalPath(item.File));
        }

        var origin = item.Origin!;
        var label = $"origin {ItemNames.OriginRef(client, origin)}";
        var key = origin.Label();
        if (originCache is null || !originCache.TryGetValue(key, out var definition))
        {
            definition = GetDefinition(client, origin.WorkspaceId, origin.ItemId!);
            originCache?.Add(key, definition);
        }

        return (string.IsNullOrEmpty(bindModelId) ? definition : RewriteDefinitionPbir(definition, bindModelId), label);
    }

    private static JsonObject RewriteDefinitionPbir(JsonObject definition, string semanticModelId)
    {
        if (!ReportDefinition.PartPayloads(definition).TryGetValue(ReportDefinition.PbirPart, out var raw))
        {
            throw new ReportDefinitionException("origin definition is missing definition.pbir");
        }

        JsonNode? pbir;
        try
        {
            pbir = JsonNode.Parse(PyText.DecodeUtf8Sig(raw));
        }
        catch (Exception exc) when (exc is JsonException or DecoderFallbackException)
        {
            throw new ReportDefinitionException($"invalid {ReportDefinition.PbirPart}: {exc.Message}", exc);
        }

        var obj = pbir as JsonObject ?? throw new ReportDefinitionException($"{ReportDefinition.PbirPart} must be a JSON object");
        return ReportDefinition.ReplacePbirPart(definition, ReportDefinition.RewriteToByConnection(obj, semanticModelId));
    }

    private static void WriteBytes(string file, byte[] payload)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(file)) is { } parent)
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllBytes(file, payload);
    }
}
