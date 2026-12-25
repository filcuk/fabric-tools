using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.PaginatedReport;

/// <summary>Paginated report download / create / overwrite / delete via Power BI (mirrors <c>paginated_report/ops.py</c>).</summary>
public static class PaginatedReportOps
{
    public static readonly PowerBiItemKind Kind = new()
    {
        Label = "paginated-report",
        DefaultName = PaginatedReportDefinition.ReportType,
        Extension = PaginatedReportDefinition.Extension,
        LocalDescription = PaginatedReportDefinition.Extension,
        GetMeta = (client, target) => client.GetReport(target.WorkspaceId, target.ItemId!),
        EnsurePath = PaginatedReportDefinition.EnsureRdlPath,
        NameFromPath = PaginatedReportDefinition.DisplayNameFromPath,
        LocalText = path => PaginatedReportDefinition.ToDiffText(PaginatedReportDefinition.LoadRdl(path)),
        RemoteText = (client, target) =>
        {
            var label = target.Label();
            PaginatedReportDefinition.EnsurePaginatedReport(client.GetReport(target.WorkspaceId, target.ItemId!), label);
            return PaginatedReportDefinition.ToDiffText(client.ExportReportDefinition(target.WorkspaceId, target.ItemId!), label);
        },
        IsDefinitionError = exc => exc is PaginatedReportDefinitionException,
        CheckMeta = (meta, label) => PaginatedReportDefinition.EnsurePaginatedReport(meta, label),
    };

    public static OpResult Download(PowerBiClient client, WorkItem item)
    {
        if (item.Target?.ItemId is null)
        {
            return new OpResult(false, "download requires workspace:artifact target");
        }

        if (item.File is null)
        {
            return new OpResult(false, "download requires a local --target path");
        }

        var target = item.Target;
        var reference = DisplayFormat.FormatItemRef(null, target.ItemId);
        string written;
        try
        {
            var meta = PaginatedReportDefinition.EnsurePaginatedReport(client.GetReport(target.WorkspaceId, target.ItemId), reference);
            reference = DisplayFormat.FormatItemRef(PaginatedReportDefinition.DisplayNameFromReport(meta), target.ItemId);
            var rdl = PaginatedReportDefinition.ValidateBytes(client.ExportReportDefinition(target.WorkspaceId, target.ItemId), reference);
            written = PaginatedReportDefinition.WriteRdl(rdl, item.File);
        }
        catch (Exception exc) when (exc is PowerBiApiException or PaginatedReportDefinitionException or IOException or UnauthorizedAccessException)
        {
            return new OpResult(
                false,
                $"download failed {reference} -> {DisplayFormat.FormatLocalPath(item.File)}: {exc.Message}",
                target.WorkspaceId,
                target.ItemId);
        }

        return new OpResult(true, $"downloaded {reference} -> {DisplayFormat.FormatLocalPath(written)}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>
    /// Create or overwrite one report from a local <c>.rdl</c> or an origin. Overwrite is keyed by the remote name, so
    /// it rejects a <paramref name="displayName"/>.
    /// </summary>
    public static OpResult Deploy(
        PowerBiClient client, WorkItem item, string? displayName = null, Dictionary<string, byte[]>? originCache = null)
    {
        if (item.Target is null)
        {
            return new OpResult(false, "deploy requires a --target");
        }

        if (item.File is null && item.Origin is null)
        {
            return new OpResult(false, "deploy requires a local path or remote --origin");
        }

        if (item.File is not null && item.Origin is not null)
        {
            return new OpResult(false, "deploy cannot mix a local path and a remote --origin");
        }

        var target = item.Target;
        try
        {
            var (rdl, sourceLabel) = ResolveSource(client, item, originCache);
            return target.IsCreate
                ? Create(client, item, rdl, sourceLabel, displayName)
                : Overwrite(client, target, rdl, sourceLabel, displayName);
        }
        catch (Exception exc) when (exc is PowerBiApiException or PaginatedReportDefinitionException)
        {
            return new OpResult(
                false, $"deploy failed {DisplayFormat.FormatItemRef(null, target.ItemId)}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }
    }

    public static OpResult Delete(PowerBiClient client, WorkItem item)
    {
        if (item.Target?.ItemId is null)
        {
            return new OpResult(false, "delete requires workspace:artifact target");
        }

        var target = item.Target;
        var reference = DisplayFormat.FormatItemRef(null, target.ItemId);
        try
        {
            var meta = PaginatedReportDefinition.EnsurePaginatedReport(client.GetReport(target.WorkspaceId, target.ItemId), reference);
            reference = DisplayFormat.FormatItemRef(PaginatedReportDefinition.DisplayNameFromReport(meta), target.ItemId);
            client.DeleteReport(target.WorkspaceId, target.ItemId);
        }
        catch (Exception exc) when (exc is PowerBiApiException or PaginatedReportDefinitionException)
        {
            return new OpResult(false, $"delete failed {reference}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"deleted {reference}", target.WorkspaceId, target.ItemId);
    }

    public static List<OpResult> RunDownloadBatch(PowerBiClient client, IReadOnlyList<WorkItem> items) =>
        RunBatch(client, items, "downloading", item => Download(client, item));

    /// <summary><paramref name="displayNames"/> align with <paramref name="items"/>; leave overwrite entries null.</summary>
    public static List<OpResult> RunDeployBatch(
        PowerBiClient client, IReadOnlyList<WorkItem> items, IReadOnlyList<string?>? displayNames = null)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<OpResult>();
        var originCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var name = displayNames is not null && index < displayNames.Count ? displayNames[index] : null;
            var verb = item.Target switch
            {
                null => "deploying",
                { IsCreate: true } => "creating",
                _ => "overwriting",
            };
            progress.Advance(ActivityStatus.StatusDetail(Kind.Label, verb, PowerBiNames.StatusName(client, Kind, item.Target, name)));
            results.Add(Deploy(client, item, name, originCache));
        }

        return results;
    }

    public static List<OpResult> RunDeleteBatch(PowerBiClient client, IReadOnlyList<WorkItem> items) =>
        RunBatch(client, items, "deleting", item => Delete(client, item));

    private static List<OpResult> RunBatch(
        PowerBiClient client, IReadOnlyList<WorkItem> items, string verb, Func<WorkItem, OpResult> run)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<OpResult>();
        foreach (var item in items)
        {
            progress.Advance(ActivityStatus.StatusDetail(Kind.Label, verb, PowerBiNames.StatusName(client, Kind, item.Target)));
            results.Add(run(item));
        }

        return results;
    }

    private static OpResult Create(PowerBiClient client, WorkItem item, byte[] rdl, string sourceLabel, string? displayName)
    {
        var workspaceId = item.Target!.WorkspaceId;
        string name;
        if (!string.IsNullOrEmpty(displayName))
        {
            name = displayName.Trim();
            if (name.Length == 0)
            {
                return new OpResult(false, "display name must be non-empty", workspaceId);
            }
        }
        else if (item.File is not null)
        {
            name = PaginatedReportDefinition.DisplayNameFromPath(item.File);
        }
        else
        {
            var origin = item.Origin!;
            name = PaginatedReportDefinition.DisplayNameFromReport(PaginatedReportDefinition.EnsurePaginatedReport(
                client.GetReport(origin.WorkspaceId, origin.ItemId!), DisplayFormat.FormatItemRef(null, origin.ItemId)));
        }

        var import = client.ImportPaginatedReport(workspaceId, rdl, name, "Abort");
        var itemId = PowerBiClient.ReportIdFromImport(import) ?? CreatedIdByName(client, workspaceId, name);
        return itemId is null
            ? new OpResult(
                true,
                $"created {name} in workspace {DisplayFormat.FormatGuid(workspaceId)} from {sourceLabel} (id unknown — check workspace)",
                workspaceId)
            : new OpResult(true, $"created {DisplayFormat.FormatItemRef(name, itemId)} from {sourceLabel}", workspaceId, itemId);
    }

    private static OpResult Overwrite(PowerBiClient client, Target target, byte[] rdl, string sourceLabel, string? displayName)
    {
        if (!string.IsNullOrEmpty(displayName))
        {
            return new OpResult(
                false,
                "paginated-report overwrite uses the existing remote report name; do not pass --name",
                target.WorkspaceId,
                target.ItemId);
        }

        var meta = PaginatedReportDefinition.EnsurePaginatedReport(
            client.GetReport(target.WorkspaceId, target.ItemId!), DisplayFormat.FormatItemRef(null, target.ItemId));
        var name = PaginatedReportDefinition.DisplayNameFromReport(meta);
        var import = client.ImportPaginatedReport(target.WorkspaceId, rdl, name, "Overwrite");
        var itemId = PowerBiClient.ReportIdFromImport(import) ?? target.ItemId;
        return new OpResult(true, $"overwrote {DisplayFormat.FormatItemRef(name, itemId)} from {sourceLabel}", target.WorkspaceId, itemId);
    }

    private static (byte[] Rdl, string Label) ResolveSource(PowerBiClient client, WorkItem item, Dictionary<string, byte[]>? originCache)
    {
        if (item.File is not null)
        {
            return (PaginatedReportDefinition.LoadRdl(item.File), DisplayFormat.FormatLocalPath(item.File));
        }

        var origin = item.Origin!;
        var key = origin.Label();
        var meta = client.GetReport(origin.WorkspaceId, origin.ItemId!);
        var label = $"origin {DisplayFormat.FormatItemRef(PaginatedReportDefinition.DisplayNameFromReport(meta), origin.ItemId)}";
        if (originCache is not null && originCache.TryGetValue(key, out var cached))
        {
            return (cached, label);
        }

        PaginatedReportDefinition.EnsurePaginatedReport(meta, label);
        var rdl = PaginatedReportDefinition.ValidateBytes(client.ExportReportDefinition(origin.WorkspaceId, origin.ItemId!), label);
        originCache?.Add(key, rdl);
        return (rdl, label);
    }

    /// <summary>Id of the only paginated report called <paramref name="name"/>, for imports that return no report.</summary>
    private static string? CreatedIdByName(PowerBiClient client, string workspaceId, string name)
    {
        try
        {
            var matches = client.ListReports(workspaceId)
                .Where(r => r.Str("name") == name && r.Str("reportType") == PaginatedReportDefinition.ReportType)
                .ToList();
            return matches.Count == 1 ? matches[0].Text("id") : null;
        }
        catch (PowerBiApiException)
        {
            return null;
        }
    }
}
