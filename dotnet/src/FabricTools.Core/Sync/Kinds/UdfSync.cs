using FabricTools.Clients;
using FabricTools.Kinds.Udf;
using FabricTools.Manifests;
using FabricTools.Ui;

namespace FabricTools.Sync.Kinds;

/// <summary>User Data Function sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/udf.py</c>).</summary>
public static class UdfSync
{
    /// <summary>Run download / deploy / compare / delete for UDFs. Service principal auth is rejected before anything else.</summary>
    public static int RunUdfCommand(SyncRequest request, Func<FabricClient>? makeClient = null)
    {
        try
        {
            UdfOps.CheckUserAuth(request.GetEnv);
        }
        catch (UdfAuthException exc)
        {
            Panels.Error(exc.Message);
            return ExitCodes.User;
        }

        return SyncOrchestrator.RunSyncCommand(BuildSpec(makeClient, request.GetEnv), request);
    }

    internal static KindSpec<FabricClient> BuildSpec(Func<FabricClient>? makeClient, Func<string, string?>? getEnv) => new()
    {
        Kind = ManifestKinds.Udf,
        StatusLabel = "udf",
        MakeClient = makeClient ?? (() => new FabricClient()),
        ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.Udf),
        ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, UdfDefinition.DisplayNameFromPath),
        RunDryRun = (client, req) => FabricDryRun.Run(
            req.Mode,
            req.Items,
            client,
            req.HasTargets,
            req.HasFiles,
            req.HasOrigins,
            UdfOps.Kind,
            path =>
            {
                UdfDefinition.ValidateLocal(path);
                return "UserDataFunction folder";
            },
            exc => exc is UdfDefinitionException,
            kindLabel: "udf"),
        ResolveDownloadFiles = (client, items) =>
            FabricConfirm.ResolveDownloadFiles(client, UdfOps.Kind, items, ".UserDataFunction", UdfDefinition.DetectPath),
        ConfirmDownload = (client, req) => FabricConfirm.ConfirmDownloadOverwrites(client, UdfOps.Kind, req.Items, req.Silent, getEnv),
        ConfirmDeploy = (client, req) => FabricConfirm.ConfirmDeploy(
            client,
            UdfOps.Kind,
            req.Items,
            req.Silent,
            UdfDefinition.DisplayNameFromPath,
            req.DisplayNames,
            req.MapLine,
            getEnv: getEnv),
        ConfirmDelete = (client, req) => FabricConfirm.ConfirmDelete(client, UdfOps.Kind, req.Items, req.Silent, getEnv),
        RunDownload = (client, req) => UdfOps.RunDownloadBatch(client, req.Items),
        RunDeploy = (client, req) => UdfOps.RunDeployBatch(
            client, req.Items, req.DisplayNames, req.GuidMaps is { Count: > 0 } maps ? maps : null),
        RunCompare = (client, req) => UdfOps.RunCompareBatch(client, req.Items),
        RunDelete = (client, req) => UdfOps.RunDeleteBatch(client, req.Items),
        SupportsRemap = true,
        ValidateFlags = SyncOrchestrator.RequireRemapDeployOnly,
        DryRunNotes = SyncOrchestrator.RemapDryRunNotes,
    };
}
