using FabricTools.Clients;
using FabricTools.Kinds.Environments;
using FabricTools.Manifests;

namespace FabricTools.Sync.Kinds;

/// <summary>Environment sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/environment.py</c>).</summary>
public static class EnvironmentSync
{
    /// <summary>Run download / deploy / compare / delete for Environments (no GUID remap; deploy never publishes).</summary>
    public static int RunEnvironmentCommand(SyncRequest request, Func<FabricClient>? makeClient = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(makeClient, request.GetEnv), request);

    internal static KindSpec<FabricClient> BuildSpec(Func<FabricClient>? makeClient, Func<string, string?>? getEnv) => new()
    {
        Kind = ManifestKinds.Environment,
        StatusLabel = "environment",
        MakeClient = makeClient ?? (() => new FabricClient()),
        ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.Environment),
        ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, EnvironmentDefinition.DisplayNameFromPath),
        RunDryRun = (client, req) => FabricDryRun.Run(
            req.Mode,
            req.Items,
            client,
            req.HasTargets,
            req.HasFiles,
            req.HasOrigins,
            EnvironmentOps.Kind,
            path =>
            {
                EnvironmentDefinition.ValidateLocal(path);
                return "Environment folder";
            },
            exc => exc is EnvironmentDefinitionException,
            kindLabel: "environment"),
        ResolveDownloadFiles = (client, items) =>
            FabricConfirm.ResolveDownloadFiles(client, EnvironmentOps.Kind, items, ".Environment", EnvironmentDefinition.DetectPath),
        ConfirmDownload = (client, req) => FabricConfirm.ConfirmDownloadOverwrites(client, EnvironmentOps.Kind, req.Items, req.Silent, getEnv),
        ConfirmDeploy = (client, req) => FabricConfirm.ConfirmDeploy(
            client,
            EnvironmentOps.Kind,
            req.Items,
            req.Silent,
            EnvironmentDefinition.DisplayNameFromPath,
            req.DisplayNames,
            null,
            getEnv: getEnv),
        ConfirmDelete = (client, req) => FabricConfirm.ConfirmDelete(client, EnvironmentOps.Kind, req.Items, req.Silent, getEnv),
        RunDownload = (client, req) => EnvironmentOps.RunDownloadBatch(client, req.Items),
        RunDeploy = (client, req) => EnvironmentOps.RunDeployBatch(
            client, req.Items, req.DisplayNames),
        RunCompare = (client, req) => EnvironmentOps.RunCompareBatch(client, req.Items),
        RunDelete = (client, req) => EnvironmentOps.RunDeleteBatch(client, req.Items),
    };
}
