using FabricTools.Clients;
using FabricTools.Kinds.Notebook;
using FabricTools.Manifests;
using FabricTools.Parsing;

namespace FabricTools.Sync.Kinds;

/// <summary>Notebook sync entry used by the CLI, interactive and pack (mirrors <c>sync/kinds/notebook.py</c>).</summary>
public static class NotebookSync
{
    private const string CellIndicesKey = "cell_indices";

    /// <summary>
    /// Run download / deploy / compare / delete for notebooks and return the exit code. <paramref name="cells"/> is
    /// deploy <c>--cells</c>; <paramref name="ignoreOutputs"/> is compare without outputs; <paramref name="makeClient"/>
    /// replaces the default <see cref="FabricClient"/> (tests).
    /// </summary>
    public static int RunNotebookCommand(
        SyncRequest request,
        IReadOnlyList<string>? cells = null,
        bool ignoreOutputs = false,
        Func<FabricClient>? makeClient = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(cells, ignoreOutputs, makeClient, request.GetEnv), request);

    internal static KindSpec<FabricClient> BuildSpec(
        IReadOnlyList<string>? cells,
        bool ignoreOutputs,
        Func<FabricClient>? makeClient,
        Func<string, string?>? getEnv) => new()
        {
            Kind = ManifestKinds.Notebook,
            StatusLabel = "notebook",
            MakeClient = makeClient ?? (() => new FabricClient()),
            ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.Notebook),
            ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, NotebookDefinition.DisplayNameFromPath),
            RunDryRun = (client, req) => NotebookValidate.RunDryRun(
                req.Mode, req.Items, client, req.HasTargets, req.HasFiles, req.HasOrigins, CellIndices(req)),
            ResolveDownloadFiles = NotebookConfirm.ResolveDownloadFiles,
            ConfirmDownload = (client, req) => NotebookConfirm.ConfirmDownloadOverwrites(client, req.Items, req.Silent, getEnv),
            ConfirmDeploy = (client, req) => NotebookConfirm.ConfirmDeployActions(
                client, req.Items, req.Silent, req.DisplayNames, CellIndices(req), req.MapLine, getEnv),
            ConfirmDelete = (client, req) => NotebookConfirm.ConfirmDeleteActions(client, req.Items, req.Silent, getEnv),
            RunDownload = (client, req) => NotebookOps.RunDownloadBatch(client, req.Items),
            RunDeploy = (client, req) => NotebookOps.RunDeployBatch(
                client,
                req.Items,
                req.DisplayNames,
                CellIndices(req),
                req.GuidMaps is { Count: > 0 } maps ? maps : null),
            RunCompare = (client, req) => NotebookCompare.RunCompareBatch(client, req.Items, ignoreOutputs),
            RunDelete = (client, req) => NotebookOps.RunDeleteBatch(client, req.Items),
            SupportsRemap = true,
            IsParseException = exc => exc is ParseException or ManifestException or CellSelectionException,
            ValidateFlags = SyncOrchestrator.RequireRemapDeployOnly,
            AfterResolve = req =>
            {
                var indices = NotebookCells.ParseCellIndices(cells);
                NotebookCells.ValidateCellsUsage(req.Mode, req.Items, indices, req.DryRun);
                req.Extras[CellIndicesKey] = indices;
            },
            DryRunNotes = SyncOrchestrator.RemapDryRunNotes,
        };

    private static List<int>? CellIndices(SyncRequest req) =>
        req.Extras.TryGetValue(CellIndicesKey, out var value) ? value as List<int> : null;
}
