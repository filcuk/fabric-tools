using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.PaginatedReport;

/// <summary>Paginated report download paths and prompts (mirrors <c>confirm.py</c>).</summary>
public static class PaginatedReportConfirm
{
    /// <summary>Normalize explicit download paths, or fill them all from remote report names (<c>.rdl</c>).</summary>
    public static List<WorkItem> ResolveDownloadFiles(PowerBiClient client, IReadOnlyList<WorkItem> items)
    {
        if (items.All(i => i.File is not null))
        {
            return ConfirmText.NormalizeExplicitDownloadFiles(items, PaginatedReportDefinition.EnsureRdlPath);
        }

        if (items.Any(i => i.File is not null))
        {
            throw new InvalidOperationException("download work items must all omit --target path or all provide it");
        }

        using (Busy("resolving download paths"))
        {
            var names = items.Select(i => i.Target is { } target
                ? PaginatedReportOps.DisplayName(client, target)
                : PaginatedReportDefinition.ReportType);
            var paths = LocalPaths.DefaultDownloadPaths(names, PaginatedReportDefinition.Extension);
            return [.. items.Select((item, index) => item with { File = paths[index] })];
        }
    }

    /// <summary>Confirm before overwriting existing local <c>.rdl</c> files.</summary>
    public static void ConfirmDownloadOverwrites(
        PowerBiClient client, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        var existing = items.Where(i => i.Target is not null && i.File is not null && ConfirmText.PathExists(i.File)).ToList();
        if (silent || existing.Count == 0)
        {
            return;
        }

        Confirm(
            "About to overwrite local path(s):",
            existing.Select(item =>
            {
                var remote = ResolveName(client, item.Target!);
                var workspace = PowerBiNames.ResolveGroupName(client, item.Target!.WorkspaceId);
                return $"  - local `{DisplayFormat.FormatLocalPath(item.File!)}` <- remote {remote} in {workspace}";
            }),
            getEnv);
    }

    /// <summary>Confirm create, or overwrite of the named remote reports.</summary>
    public static void ConfirmDeploy(
        PowerBiClient client,
        IReadOnlyList<WorkItem> items,
        bool silent,
        IReadOnlyList<string>? displayNames = null,
        Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0 || items[0].Target is not { } first)
        {
            return;
        }

        if (first.IsCreate)
        {
            Confirm(
                "About to create paginated-report item(s):",
                items.Select((item, index) =>
                {
                    var workspace = PowerBiNames.ResolveGroupName(client, item.Target!.WorkspaceId);
                    var name = displayNames is not null && index < displayNames.Count && displayNames[index].Length > 0 ? displayNames[index]
                        : item.File is not null ? PaginatedReportDefinition.DisplayNameFromPath(item.File)
                        : item.Origin is not null ? ResolveName(client, item.Origin)
                        : "(unnamed)";
                    return $"  - '{name}' in {workspace}{SourcePhrase(client, item, " from")}";
                }),
                getEnv);
            return;
        }

        Confirm(
            "About to overwrite remote paginated-report item(s):",
            items.Select(item =>
            {
                var workspace = PowerBiNames.ResolveGroupName(client, item.Target!.WorkspaceId);
                return $"  - {ResolveName(client, item.Target)} in {workspace}{SourcePhrase(client, item, " with")}";
            }),
            getEnv);
    }

    public static void ConfirmDelete(
        PowerBiClient client, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0)
        {
            return;
        }

        Confirm(
            "About to delete remote paginated-report item(s):",
            items.Select(item =>
            {
                var workspace = PowerBiNames.ResolveGroupName(client, item.Target!.WorkspaceId);
                return $"  - {ResolveName(client, item.Target)} in {workspace}";
            }),
            getEnv);
    }

    /// <summary><c>Name (shortid)</c>, or <c>shortid (unavailable: …)</c>.</summary>
    private static string ResolveName(PowerBiClient client, Target target)
    {
        if (target.ItemId is null)
        {
            return "(new paginated-report)";
        }

        JsonObject data;
        try
        {
            data = client.GetReport(target.WorkspaceId, target.ItemId);
        }
        catch (PowerBiApiException exc)
        {
            return $"{DisplayFormat.FormatGuid(target.ItemId)} (unavailable: {exc.Message})";
        }

        return DisplayFormat.FormatItemRef(ItemNames.Truthy(data["name"]), target.ItemId);
    }

    private static string SourcePhrase(PowerBiClient client, WorkItem item, string prefix) =>
        item.File is not null ? $"{prefix} `{DisplayFormat.FormatLocalPath(item.File)}`"
        : item.Origin is not null
            ? $"{prefix} origin {ResolveName(client, item.Origin)} in {PowerBiNames.ResolveGroupName(client, item.Origin.WorkspaceId)}"
            : string.Empty;

    /// <summary>Resolve <paramref name="itemLines"/> under the spinner, then ask.</summary>
    private static void Confirm(string header, IEnumerable<string> itemLines, Func<string, string?>? getEnv)
    {
        List<string> lines = [header];
        using (Busy("resolving targets"))
        {
            lines.AddRange(itemLines);
        }

        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
    }

    private static IDisposable Busy(string action) =>
        ActivityStatus.Busy(ActivityStatus.StatusDetail(PaginatedReportOps.StatusLabel, action));
}
