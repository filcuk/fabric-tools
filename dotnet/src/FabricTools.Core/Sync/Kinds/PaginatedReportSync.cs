using FabricTools.Clients;
using FabricTools.Kinds.PaginatedReport;
using FabricTools.Manifests;

namespace FabricTools.Sync.Kinds;

/// <summary>Paginated report sync entry for the CLI, interactive and pack (mirrors <c>sync/kinds/paginated_report.py</c>).</summary>
public static class PaginatedReportSync
{
    /// <summary>Run download / deploy / compare / delete for paginated reports (Power BI only; no GUID remap).</summary>
    public static int RunPaginatedReportCommand(SyncRequest request, Func<PowerBiClient>? makeClient = null) =>
        SyncOrchestrator.RunSyncCommand(BuildSpec(makeClient, request.GetEnv), request);

    internal static KindSpec<PowerBiClient> BuildSpec(Func<PowerBiClient>? makeClient, Func<string, string?>? getEnv) => new()
    {
        Kind = ManifestKinds.PaginatedReport,
        StatusLabel = PaginatedReportOps.Kind.Label,
        MakeClient = makeClient ?? (() => new PowerBiClient()),
        ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.PaginatedReport),
        ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, PaginatedReportDefinition.DisplayNameFromPath),
        RunDryRun = (client, req) => PowerBiDryRun.Run(client, PaginatedReportOps.Kind, req),
        ResolveDownloadFiles = (client, items) => PowerBiConfirm.ResolveDownloadFiles(client, PaginatedReportOps.Kind, items),
        ConfirmDownload = (client, req) => PowerBiConfirm.ConfirmDownloadOverwrites(client, PaginatedReportOps.Kind, req.Items, req.Silent, getEnv),
        ConfirmDeploy = (client, req) => PowerBiConfirm.ConfirmDeploy(client, PaginatedReportOps.Kind, req.Items, req.Silent, req.DisplayNames, getEnv),
        ConfirmDelete = (client, req) => PowerBiConfirm.ConfirmDelete(client, PaginatedReportOps.Kind, req.Items, req.Silent, getEnv),
        RunDownload = (client, req) => PaginatedReportOps.RunDownloadBatch(client, req.Items),
        RunDeploy = (client, req) => PaginatedReportOps.RunDeployBatch(client, req.Items, DeployNames(req)),
        RunCompare = (client, req) => PowerBiCompare.RunBatch(client, PaginatedReportOps.Kind, req.Items),
        RunDelete = (client, req) => PaginatedReportOps.RunDeleteBatch(client, req.Items),
    };

    /// <summary>
    /// Names for the deploy batch. Overwrite keeps the remote name, so only a <c>--name</c> the user gave is passed on (and
    /// rejected); names taken from the file or manifest are not. Python passes those too, so its overwrite always fails
    /// (see BREAKING.md).
    /// </summary>
    private static List<string?> DeployNames(SyncRequest req) =>
        [.. req.Items.Select((item, index) => item.Target is { IsCreate: true } ? req.DisplayNames?[index] : GivenName(req.Names, index))];

    private static string? GivenName(IReadOnlyList<string?>? names, int index) =>
        names is not { Count: > 0 } ? null : names.Count == 1 ? names[0] : names[index];
}
