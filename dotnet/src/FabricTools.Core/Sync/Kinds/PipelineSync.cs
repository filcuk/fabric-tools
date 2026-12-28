using FabricTools.Clients;
using FabricTools.Kinds.Pipeline;
using FabricTools.Manifests;

namespace FabricTools.Sync.Kinds;

/// <summary>DataPipeline sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/pipeline.py</c>).</summary>
public static class PipelineSync
{
    /// <summary>Run download / deploy / compare / delete for DataPipeline; <paramref name="includeSchedules"/> is <c>--include-schedules</c>.</summary>
    public static int RunPipelineCommand(SyncRequest request, bool includeSchedules = false, Func<FabricClient>? makeClient = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(includeSchedules, makeClient, request.GetEnv), request);

    internal static IReadOnlyList<string> DeployNotes(bool isCreate, bool includeSchedules) => (isCreate, includeSchedules) switch
    {
        (true, true) => ["Source .schedules will be included when present (create has no existing schedule to preserve)."],
        (true, false) => ["Pipeline-only: .schedules will not be sent (use --include-schedules / -i to sync schedules)."],
        (false, true) => ["Source .schedules will replace remote schedules (or clear them if the source has none)."],
        (false, false) =>
        [
            "Pipeline-only: each target's existing .schedules will be reattached so remote schedules stay untouched "
            + "(use --include-schedules / -i to sync schedules from the source).",
        ],
    };

    internal static KindSpec<FabricClient> BuildSpec(bool includeSchedules, Func<FabricClient>? makeClient, Func<string, string?>? getEnv) => new()
    {
        Kind = ManifestKinds.Pipeline,
        StatusLabel = "pipeline",
        MakeClient = makeClient ?? (() => new FabricClient()),
        ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.Pipeline),
        ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, PipelineDefinition.DisplayNameFromPath),
        RunDryRun = (client, req) => FabricDryRun.Run(
            req.Mode,
            req.Items,
            client,
            req.HasTargets,
            req.HasFiles,
            req.HasOrigins,
            PipelineOps.Kind,
            path =>
            {
                PipelineDefinition.ValidateLocal(path);
                return "DataPipeline folder";
            },
            exc => exc is PipelineDefinitionException,
            kindLabel: "pipeline"),
        ResolveDownloadFiles = (client, items) =>
            FabricConfirm.ResolveDownloadFiles(client, PipelineOps.Kind, items, ".DataPipeline", PipelineDefinition.DetectPath),
        ConfirmDownload = (client, req) => FabricConfirm.ConfirmDownloadOverwrites(client, PipelineOps.Kind, req.Items, req.Silent, getEnv),
        ConfirmDeploy = (client, req) => FabricConfirm.ConfirmDeploy(
            client,
            PipelineOps.Kind,
            req.Items,
            req.Silent,
            PipelineDefinition.DisplayNameFromPath,
            req.DisplayNames,
            req.MapLine,
            getEnv: getEnv,
            notes: isCreate => DeployNotes(isCreate, includeSchedules)),
        ConfirmDelete = (client, req) => FabricConfirm.ConfirmDelete(client, PipelineOps.Kind, req.Items, req.Silent, getEnv),
        RunDownload = (client, req) => PipelineOps.RunDownloadBatch(client, req.Items, includeSchedules),
        RunDeploy = (client, req) => PipelineOps.RunDeployBatch(
            client, req.Items, req.DisplayNames, includeSchedules, req.GuidMaps is { Count: > 0 } maps ? maps : null),
        RunCompare = (client, req) => PipelineOps.RunCompareBatch(client, req.Items, includeSchedules),
        RunDelete = (client, req) => PipelineOps.RunDeleteBatch(client, req.Items),
        SupportsRemap = true,
        ValidateFlags = SyncOrchestrator.RequireRemapDeployOnly,
        DryRunNotes = SyncOrchestrator.RemapDryRunNotes,
    };
}
