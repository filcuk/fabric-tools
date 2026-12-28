using FabricTools.Clients;
using FabricTools.Kinds.DataflowGen1;
using FabricTools.Manifests;
using FabricTools.Parsing;

namespace FabricTools.Sync.Kinds;

/// <summary>Dataflow Gen1 sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/dataflow_gen1.py</c>).</summary>
public static class DataflowGen1Sync
{
    /// <summary>Run download / deploy (create only) / compare / delete for Gen1 dataflows (Power BI only).</summary>
    public static int RunDataflowGen1Command(SyncRequest request, Func<PowerBiClient>? makeClient = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(makeClient, request.GetEnv), request);

    internal static KindSpec<PowerBiClient> BuildSpec(Func<PowerBiClient>? makeClient, Func<string, string?>? getEnv) => new()
    {
        Kind = ManifestKinds.DataflowGen1,
        StatusLabel = DataflowGen1Ops.Kind.Label,
        MakeClient = makeClient ?? (() => new PowerBiClient()),
        ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.DataflowGen1, deployCreateOnly: true),
        ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, NameFromFile),
        RunDryRun = (client, req) => PowerBiDryRun.Run(client, DataflowGen1Ops.Kind, req),
        ResolveDownloadFiles = (client, items) => PowerBiConfirm.ResolveDownloadFiles(client, DataflowGen1Ops.Kind, items),
        ConfirmDownload = (client, req) => PowerBiConfirm.ConfirmDownloadOverwrites(client, DataflowGen1Ops.Kind, req.Items, req.Silent, getEnv),
        ConfirmDeploy = (client, req) => PowerBiConfirm.ConfirmDeploy(client, DataflowGen1Ops.Kind, req.Items, req.Silent, req.DisplayNames, getEnv),
        ConfirmDelete = (client, req) => PowerBiConfirm.ConfirmDelete(client, DataflowGen1Ops.Kind, req.Items, req.Silent, getEnv),
        RunDownload = (client, req) => DataflowGen1Ops.RunDownloadBatch(client, req.Items),
        RunDeploy = (client, req) => DataflowGen1Ops.RunDeployBatch(client, req.Items, req.DisplayNames),
        RunCompare = (client, req) => PowerBiCompare.RunBatch(client, DataflowGen1Ops.Kind, req.Items),
        RunDelete = (client, req) => DataflowGen1Ops.RunDeleteBatch(client, req.Items),
    };

    /// <summary>The name inside the file, not its stem; an invalid file is a user error before sign-in.</summary>
    private static string NameFromFile(string path)
    {
        try
        {
            return DataflowGen1Definition.DisplayNameFromModel(DataflowGen1Definition.LoadModel(path));
        }
        catch (DataflowGen1DefinitionException exc)
        {
            throw new ParseException(exc.Message);
        }
    }
}
