using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Kinds.PaginatedReport;
using FabricTools.Manifests;
using FabricTools.Parsing;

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
        StatusLabel = PaginatedReportOps.StatusLabel,
        MakeClient = makeClient ?? (() => new PowerBiClient()),
        ResolveInputs = SyncOrchestrator.StandardResolve(ManifestKinds.PaginatedReport),
        ResolveDeployNames = (items, names) => SyncCommon.ResolveDeployNames(items, names, PaginatedReportDefinition.DisplayNameFromPath),
        RunDryRun = DryRun,
        ResolveDownloadFiles = PaginatedReportConfirm.ResolveDownloadFiles,
        ConfirmDownload = (client, req) => PaginatedReportConfirm.ConfirmDownloadOverwrites(client, req.Items, req.Silent, getEnv),
        ConfirmDeploy = (client, req) => PaginatedReportConfirm.ConfirmDeploy(client, req.Items, req.Silent, req.DisplayNames, getEnv),
        ConfirmDelete = (client, req) => PaginatedReportConfirm.ConfirmDelete(client, req.Items, req.Silent, getEnv),
        RunDownload = (client, req) => PaginatedReportOps.RunDownloadBatch(client, req.Items),
        RunDeploy = (client, req) => PaginatedReportOps.RunDeployBatch(client, req.Items, DeployNames(req)),
        RunCompare = (client, req) => PaginatedReportCompare.RunCompareBatch(client, req.Items),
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

    /// <summary>Check each local <c>.rdl</c> once, then origin and target workspaces / reports.</summary>
    private static List<CheckResult> DryRun(PowerBiClient? client, SyncRequest req)
    {
        var results = new List<CheckResult>();
        if (req.HasFiles)
        {
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in req.Items.Select(i => i.File).OfType<string>().Where(f => seenFiles.Add(Path.GetFullPath(f))))
            {
                try
                {
                    PaginatedReportDefinition.ValidateLocal(file);
                    results.Add(new CheckResult(true, $"local ok: {DisplayFormat.FormatLocalPath(file)} (.rdl)"));
                }
                catch (PaginatedReportDefinitionException exc)
                {
                    results.Add(new CheckResult(false, $"local fail: {DisplayFormat.FormatLocalPath(file)} — {exc.Message}"));
                }
            }
        }

        if (!req.HasTargets && !req.HasOrigins)
        {
            return results;
        }

        if (client is null)
        {
            results.Add(new CheckResult(false, "remote fail: Power BI client is required"));
            return results;
        }

        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        var seenItems = new HashSet<string>(StringComparer.Ordinal);
        void Check(Target remote, string role)
        {
            if (seenGroups.Add(remote.WorkspaceId))
            {
                results.Add(PowerBiNames.CheckGroup(client, remote.WorkspaceId));
            }

            if (remote.ItemId is not null && seenItems.Add(remote.Label()))
            {
                results.Add(CheckReport(client, remote, req.Mode, role));
            }
        }

        if (req.HasOrigins)
        {
            foreach (var origin in req.Items.Select(i => i.Origin).OfType<Target>().Where(o => o.ItemId is not null))
            {
                Check(origin, "origin");
            }
        }

        if (req.HasTargets)
        {
            foreach (var target in req.Items.Select(i => i.Target).OfType<Target>())
            {
                Check(target, "target");
            }
        }

        return results;
    }

    private static CheckResult CheckReport(PowerBiClient client, Target target, CommandMode mode, string role)
    {
        var id = DisplayFormat.FormatGuid(target.ItemId!);
        try
        {
            var data = PaginatedReportDefinition.EnsurePaginatedReport(client.GetReport(target.WorkspaceId, target.ItemId!), id);
            var name = ItemNames.Truthy(data["name"]) ?? target.ItemId;
            return new CheckResult(true, $"remote ok: {role} paginated-report '{name}' ({id}) [{mode.ToWord()}]");
        }
        catch (Exception exc) when (exc is PowerBiApiException or PaginatedReportDefinitionException)
        {
            return new CheckResult(false, $"remote fail: {role} {id} — {exc.Message}");
        }
    }
}
