using FabricTools.Clients;
using FabricTools.Kinds.VariableLibrary;
using FabricTools.Manifests;

namespace FabricTools.Sync.Kinds;

/// <summary>Variable Library sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/variable_library.py</c>).</summary>
public static class VariableLibrarySync
{
    /// <summary>Run download / deploy / compare / delete for Variable Libraries (no GUID remap).</summary>
    public static int RunVariableLibraryCommand(SyncRequest request, Func<FabricClient>? makeClient = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(makeClient, request.GetEnv), request);

    internal static KindSpec<FabricClient> BuildSpec(Func<FabricClient>? makeClient, Func<string, string?>? getEnv) => new()
    {
        Kind = ManifestKinds.VariableLibrary,
        StatusLabel = "variable-library",
        MakeClient = makeClient ?? (() => new FabricClient()),
        ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.VariableLibrary),
        ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, VariableLibraryDefinition.DisplayNameFromPath),
        RunDryRun = (client, req) => FabricDryRun.Run(
            req.Mode,
            req.Items,
            client,
            req.HasTargets,
            req.HasFiles,
            req.HasOrigins,
            VariableLibraryOps.Kind,
            path =>
            {
                VariableLibraryDefinition.ValidateLocal(path);
                return "VariableLibrary folder";
            },
            exc => exc is VariableLibraryDefinitionException,
            kindLabel: "variable-library"),
        ResolveDownloadFiles = (client, items) =>
            FabricConfirm.ResolveDownloadFiles(client, VariableLibraryOps.Kind, items, ".VariableLibrary", VariableLibraryDefinition.DetectPath),
        ConfirmDownload = (client, req) => FabricConfirm.ConfirmDownloadOverwrites(client, VariableLibraryOps.Kind, req.Items, req.Silent, getEnv),
        ConfirmDeploy = (client, req) => FabricConfirm.ConfirmDeploy(
            client,
            VariableLibraryOps.Kind,
            req.Items,
            req.Silent,
            VariableLibraryDefinition.DisplayNameFromPath,
            req.DisplayNames,
            null,
            getEnv: getEnv),
        ConfirmDelete = (client, req) => FabricConfirm.ConfirmDelete(client, VariableLibraryOps.Kind, req.Items, req.Silent, getEnv),
        RunDownload = (client, req) => VariableLibraryOps.RunDownloadBatch(client, req.Items),
        RunDeploy = (client, req) => VariableLibraryOps.RunDeployBatch(
            client, req.Items, req.DisplayNames),
        RunCompare = (client, req) => VariableLibraryOps.RunCompareBatch(client, req.Items),
        RunDelete = (client, req) => VariableLibraryOps.RunDeleteBatch(client, req.Items),
    };
}
