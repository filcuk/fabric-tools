using FabricTools.Clients;
using FabricTools.Kinds.SemanticModel;
using FabricTools.Manifests;
using FabricTools.Parsing;

namespace FabricTools.Sync.Kinds;

/// <summary>Semantic model sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/semantic_model.py</c>).</summary>
public static class SemanticModelSync
{
    /// <summary>
    /// Run download / deploy / compare / delete for semantic models. <paramref name="excludeReport"/> is deploy-only and reserved
    /// for thick <c>.pbix</c> (no-op for folders); <paramref name="makePowerBi"/> lists bound reports for the confirm prompts.
    /// </summary>
    public static int RunSemanticModelCommand(
        SyncRequest request, bool excludeReport = false, Func<FabricClient>? makeClient = null, Func<PowerBiClient>? makePowerBi = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(excludeReport, makeClient, makePowerBi, request.GetEnv), request);

    internal static KindSpec<FabricClient> BuildSpec(
        bool excludeReport, Func<FabricClient>? makeClient, Func<PowerBiClient>? makePowerBi, Func<string, string?>? getEnv)
    {
        var powerBi = makePowerBi ?? (() => new PowerBiClient());
        return new()
        {
            Kind = ManifestKinds.SemanticModel,
            StatusLabel = "semantic-model",
            MakeClient = makeClient ?? (() => new FabricClient()),
            ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.SemanticModel),
            ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, SemanticModelDefinition.DisplayNameFromPath),
            RunDryRun = (client, req) => FabricDryRun.Run(
                req.Mode,
                req.Items,
                client,
                req.HasTargets,
                req.HasFiles,
                req.HasOrigins,
                SemanticModelOps.Kind,
                path =>
                {
                    SemanticModelDefinition.ValidateLocal(path);
                    return "SemanticModel folder";
                },
                exc => exc is SemanticModelDefinitionException,
                kindLabel: "semantic-model"),
            ResolveDownloadFiles = SemanticModelConfirm.ResolveDownloadFiles,
            ConfirmDownload = (client, req) => SemanticModelConfirm.ConfirmDownloadOverwrites(client, req.Items, req.Silent, getEnv),
            ConfirmDeploy = (client, req) => SemanticModelConfirm.ConfirmDeploy(client, powerBi, req.Items, req.Silent, req.DisplayNames, getEnv),
            ConfirmDelete = (client, req) => SemanticModelConfirm.ConfirmDelete(client, powerBi, req.Items, req.Silent, getEnv),
            RunDownload = (client, req) => SemanticModelOps.RunDownloadBatch(client, req.Items),
            RunDeploy = (client, req) => SemanticModelOps.RunDeployBatch(client, req.Items, req.DisplayNames),
            RunCompare = (client, req) => SemanticModelOps.RunCompareBatch(client, req.Items),
            RunDelete = (client, req) => SemanticModelOps.RunDeleteBatch(client, req.Items),
            ValidateFlags = req =>
            {
                if (excludeReport && req.Mode != CommandMode.Deploy)
                {
                    throw SyncCommon.ExitError("--exclude-report / -e is only valid on semantic-model deploy (delete always follows service cascade).");
                }
            },
            AfterResolve = req =>
            {
                if (req.Mode == CommandMode.Deploy
                    && req.Items.Any(i => i.File is not null && Path.GetExtension(i.File).Equals(".pbix", StringComparison.OrdinalIgnoreCase)))
                {
                    throw SyncCommon.ExitError(
                        "semantic-model deploy from .pbix is not supported yet (folder *.SemanticModel only; PBIX skipReport via --exclude-report comes with report support).");
                }
            },
        };
    }
}
