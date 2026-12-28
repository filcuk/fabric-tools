using FabricTools.Clients;
using FabricTools.Kinds.OrgApp;
using FabricTools.Manifests;

namespace FabricTools.Sync.Kinds;

/// <summary>Org App sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/org_app.py</c>).</summary>
public static class OrgAppSync
{
    /// <summary>Run download / deploy / compare / delete for Org Apps (no GUID remap or publish).</summary>
    public static int RunOrgAppCommand(SyncRequest request, Func<FabricClient>? makeClient = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(makeClient, request.GetEnv), request);

    internal static KindSpec<FabricClient> BuildSpec(Func<FabricClient>? makeClient, Func<string, string?>? getEnv) => new()
    {
        Kind = ManifestKinds.OrgApp,
        StatusLabel = "org-app",
        MakeClient = makeClient ?? (() => new FabricClient()),
        ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.OrgApp),
        ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, OrgAppDefinition.DisplayNameFromPath),
        RunDryRun = (client, req) => FabricDryRun.Run(
            req.Mode,
            req.Items,
            client,
            req.HasTargets,
            req.HasFiles,
            req.HasOrigins,
            OrgAppOps.Kind,
            path =>
            {
                OrgAppDefinition.ValidateLocal(path);
                return "OrgApp folder";
            },
            exc => exc is OrgAppDefinitionException,
            kindLabel: "org-app"),
        ResolveDownloadFiles = (client, items) =>
            FabricConfirm.ResolveDownloadFiles(client, OrgAppOps.Kind, items, ".OrgApp", OrgAppDefinition.DetectPath),
        ConfirmDownload = (client, req) => FabricConfirm.ConfirmDownloadOverwrites(client, OrgAppOps.Kind, req.Items, req.Silent, getEnv),
        ConfirmDeploy = (client, req) => FabricConfirm.ConfirmDeploy(
            client,
            OrgAppOps.Kind,
            req.Items,
            req.Silent,
            OrgAppDefinition.DisplayNameFromPath,
            req.DisplayNames,
            null,
            getEnv: getEnv),
        ConfirmDelete = (client, req) => FabricConfirm.ConfirmDelete(client, OrgAppOps.Kind, req.Items, req.Silent, getEnv),
        RunDownload = (client, req) => OrgAppOps.RunDownloadBatch(client, req.Items),
        RunDeploy = (client, req) => OrgAppOps.RunDeployBatch(
            client, req.Items, req.DisplayNames),
        RunCompare = (client, req) => OrgAppOps.RunCompareBatch(client, req.Items),
        RunDelete = (client, req) => OrgAppOps.RunDeleteBatch(client, req.Items),
    };
}
