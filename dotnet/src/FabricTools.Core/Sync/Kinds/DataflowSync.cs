using FabricTools.Clients;
using FabricTools.Kinds.Dataflow;
using FabricTools.Manifests;
using FabricTools.Ui;

namespace FabricTools.Sync.Kinds;

/// <summary>Dataflow Gen2 sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/dataflow.py</c>).</summary>
public static class DataflowSync
{
    /// <summary>Run download / deploy / compare / delete for Dataflow Gen2; <paramref name="publish"/> is deploy <c>--publish</c>.</summary>
    public static int RunDataflowCommand(SyncRequest request, bool publish = false, Func<FabricClient>? makeClient = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(publish, makeClient, request.GetEnv), request);

    internal static KindSpec<FabricClient> BuildSpec(bool publish, Func<FabricClient>? makeClient, Func<string, string?>? getEnv) => new()
    {
        Kind = ManifestKinds.Dataflow,
        StatusLabel = "dataflow",
        MakeClient = makeClient ?? (() => new FabricClient()),
        ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.Dataflow),
        ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, DataflowDefinition.DisplayNameFromPath),
        RunDryRun = (client, req) => FabricDryRun.Run(
            req.Mode,
            req.Items,
            client,
            req.HasTargets,
            req.HasFiles,
            req.HasOrigins,
            DataflowOps.Kind,
            path =>
            {
                DataflowDefinition.ValidateLocal(path);
                return "Dataflow folder";
            },
            exc => exc is DataflowDefinitionException,
            kindLabel: "dataflow"),
        ResolveDownloadFiles = (client, items) =>
            FabricConfirm.ResolveDownloadFiles(client, DataflowOps.Kind, items, ".Dataflow", DataflowDefinition.DetectPath),
        ConfirmDownload = (client, req) => FabricConfirm.ConfirmDownloadOverwrites(client, DataflowOps.Kind, req.Items, req.Silent, getEnv),
        ConfirmDeploy = (client, req) => FabricConfirm.ConfirmDeploy(
            client,
            DataflowOps.Kind,
            req.Items,
            req.Silent,
            DataflowDefinition.DisplayNameFromPath,
            req.DisplayNames,
            req.MapLine,
            publish ? ["Will publish (Apply Changes) after each successful deploy."] : null,
            getEnv: getEnv),
        ConfirmDelete = (client, req) => FabricConfirm.ConfirmDelete(client, DataflowOps.Kind, req.Items, req.Silent, getEnv),
        RunDownload = (client, req) => DataflowOps.RunDownloadBatch(client, req.Items),
        RunDeploy = (client, req) => DataflowOps.RunDeployBatch(
            client, req.Items, req.DisplayNames, req.GuidMaps is { Count: > 0 } maps ? maps : null, publish),
        RunCompare = (client, req) => DataflowOps.RunCompareBatch(client, req.Items),
        RunDelete = (client, req) => DataflowOps.RunDeleteBatch(client, req.Items),
        SupportsRemap = true,
        ValidateFlags = req =>
        {
            SyncOrchestrator.RequireRemapDeployOnly(req);
            if (publish && req.Mode != CommandMode.Deploy)
            {
                throw SyncCommon.ExitError("--publish / -p is only valid with deploy");
            }
        },
        DryRunNotes = req =>
        {
            SyncOrchestrator.RemapDryRunNotes(req);
            if (publish)
            {
                Echo.Line("publish: would run Apply Changes after each successful deploy", Palette.Ok);
            }
        },
    };
}
