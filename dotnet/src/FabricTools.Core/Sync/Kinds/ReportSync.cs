using FabricTools.Clients;
using FabricTools.Kinds.Report;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Ui;

namespace FabricTools.Sync.Kinds;

/// <summary>Report sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/report.py</c>).</summary>
public static class ReportSync
{
    private const string SemanticModelIdsKey = "sm_ids";
    private const string JoinModelPathsKey = "join_model_paths";

    /// <summary>
    /// Run download / deploy / compare / delete for reports. Joins a packable semantic model unless
    /// <paramref name="excludeModel"/>; <paramref name="makePowerBi"/> serves bind lookups, <c>.pbix</c> and prompts.
    /// </summary>
    public static int RunReportCommand(
        SyncRequest request, bool excludeModel = false, Func<FabricClient>? makeClient = null, Func<PowerBiClient>? makePowerBi = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(excludeModel, makeClient, makePowerBi ?? ReportOps.DefaultPowerBi, request.GetEnv), request);

    internal static KindSpec<FabricClient> BuildSpec(
        bool excludeModel, Func<FabricClient>? makeClient, Func<PowerBiClient> makePowerBi, Func<string, string?>? getEnv)
    {
        var standard = SyncOrchestrator.StandardResolve(ManifestKinds.Report);
        return new()
        {
            Kind = ManifestKinds.Report,
            StatusLabel = "report",
            MakeClient = makeClient ?? (() => new FabricClient()),
            ResolveInputs = (req, listItems, kindLabel) =>
            {
                req.Extras[SemanticModelIdsKey] = ManifestSemanticModelIds(req);
                return standard(req, listItems, kindLabel);
            },
            ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, ReportDefinition.DisplayNameFromPath),
            RunDryRun = (client, req) => FabricDryRun.Run(
                req.Mode,
                req.Items,
                client,
                req.HasTargets,
                req.HasFiles,
                req.HasOrigins,
                ReportOps.Kind,
                path => ValidateLocal(path, req.Mode),
                exc => exc is ReportDefinitionException,
                kindLabel: "report"),
            ResolveDownloadFiles = ReportConfirm.ResolveDownloadFiles,
            ConfirmDownload = (client, req) => ReportConfirm.ConfirmDownloadOverwrites(client, req.Items, req.Silent, getEnv),
            ConfirmDeploy = (client, req) => ReportConfirm.ConfirmDeploy(
                client, makePowerBi, req.Items, req.Silent, req.DisplayNames, excludeModel, req.Extras.GetValueOrDefault(JoinModelPathsKey) as List<string?>, getEnv),
            ConfirmDelete = (client, req) => ReportConfirm.ConfirmDelete(client, makePowerBi, req.Items, req.Silent, getEnv),
            RunDownload = (client, req) => ReportOps.RunDownloadBatch(client, req.Items, excludeModel, req.Silent, makePowerBi: makePowerBi),
            RunDeploy = (client, req) => ReportOps.RunDeployBatch(
                client, req.Items, req.DisplayNames, excludeModel, SemanticModelIds(req), makePowerBi: makePowerBi),
            RunCompare = (client, req) => ReportCompare.RunCompareBatch(client, req.Items, excludeModel, req.Silent, makePowerBi: makePowerBi),
            RunDelete = (client, req) => ReportOps.RunDeleteBatch(client, req.Items),
            ValidateFlags = req =>
            {
                if (excludeModel && req.Mode == CommandMode.Delete)
                {
                    throw SyncCommon.ExitError("--exclude-model / -e is not used on report delete (delete always removes the report only).");
                }
            },
            PrepareDeploy = (req, _) => req.Extras[JoinModelPathsKey] = req.Items.Select(item => JoinModelPath(item, excludeModel)).ToList(),
            // Dry-run writes the resolved ids; execute deploy takes them from the op results.
            ManifestSemanticModelIds = req => req.DryRun ? SemanticModelIds(req) : null,
            EchoCreated = result =>
            {
                SyncOrchestrator.DefaultEchoCreated(result);
                if (result.Ok && !string.IsNullOrEmpty(result.WorkspaceId) && !string.IsNullOrEmpty(result.ItemId)
                    && result.Message.Contains("created", StringComparison.Ordinal) && !string.IsNullOrEmpty(result.SemanticModelId))
                {
                    Echo.Line($"semanticModelId: {result.SemanticModelId}", Palette.Id);
                }
            },
        };
    }

    private static List<string?>? SemanticModelIds(SyncRequest req) => req.Extras.GetValueOrDefault(SemanticModelIdsKey) as List<string?>;

    /// <summary>Per-entry <c>semanticModelId</c> when the run is driven by <c>-m</c> alone (no CLI targets / origins).</summary>
    private static List<string?>? ManifestSemanticModelIds(SyncRequest req)
    {
        if (req.PackEntries is { } pack)
        {
            return Manifest.SemanticModelIds(pack);
        }

        if (string.IsNullOrEmpty(req.Manifest) || req.TargetValues is { Count: > 0 } || req.OriginValues is { Count: > 0 })
        {
            return null;
        }

        try
        {
            return [.. Manifest.Load(Manifest.ResolvePath(req.Manifest)).Entries.Select(e => e.SemanticModelId)];
        }
        catch (ManifestException)
        {
            return null; // The standard resolve reports the manifest error.
        }
    }

    private static string? JoinModelPath(WorkItem item, bool excludeModel)
    {
        if (excludeModel || item.File is null || ReportDefinition.IsPbix(item.File))
        {
            return null;
        }

        try
        {
            return ReportDefinition.PackableLocalModel(item.File);
        }
        catch (ReportDefinitionException)
        {
            return null;
        }
    }

    /// <summary>Dry-run local check: <c>.pbix</c> files (never for compare) or report folders.</summary>
    private static string ValidateLocal(string path, CommandMode mode)
    {
        if (ReportDefinition.IsPbix(path))
        {
            if (mode == CommandMode.Compare)
            {
                throw new ReportDefinitionException("compare does not support .pbix (use a *.Report folder or remote --origin)");
            }

            return File.Exists(path) ? ".pbix" : throw new ReportDefinitionException("file not found");
        }

        ReportDefinition.ValidateLocal(path);
        return "Report folder";
    }
}
