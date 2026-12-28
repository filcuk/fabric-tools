using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Display;
using FabricTools.Kinds.SemanticModel;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.Report;

/// <summary>Report download paths and prompts naming joined models and shared consumers (mirrors <c>confirm.py</c>).</summary>
public static class ReportConfirm
{
    /// <summary>Fabric display name of a report target (item id on failure, <c>Report</c> without one).</summary>
    public static string DisplayName(FabricClient client, Target target) =>
        target.ItemId is null ? "Report" : ItemNames.ItemDisplayName(client, target);

    /// <summary>Fill missing download destinations from remote names (<c>.Report</c>); explicit <c>.pbix</c> paths are kept.</summary>
    public static List<WorkItem> ResolveDownloadFiles(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricConfirm.ResolveDownloadFiles(client, ReportOps.Kind, items, ".Report", ReportDefinition.NormalizeDownloadPath);

    /// <summary>Confirm before overwriting existing local report folders or <c>.pbix</c> files.</summary>
    public static void ConfirmDownloadOverwrites(FabricClient client, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0)
        {
            return;
        }

        var existing = items.Where(i => i.Target is not null && i.File is not null && ConfirmText.PathExists(i.File)).ToList();
        if (existing.Count == 0)
        {
            return;
        }

        var lines = new List<string> { "About to overwrite local path(s):" };
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("report", "resolving targets")))
        {
            foreach (var item in existing)
            {
                var workspace = ItemNames.ResolveWorkspaceName(client, item.Target!.WorkspaceId);
                var remote = ItemNames.ResolveItemName(client, item.Target);
                lines.Add($"  - {DisplayFormat.FormatLocalPath(item.File!)}  (from {remote} in {workspace})");
            }
        }

        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
    }

    /// <summary>Confirm create (with joined / embedded model lines), then overwrite (with model and shared-consumer impact).</summary>
    public static void ConfirmDeploy(
        FabricClient client,
        Func<PowerBiClient> makePowerBi,
        IReadOnlyList<WorkItem> items,
        bool silent,
        IReadOnlyList<string>? displayNames = null,
        bool excludeModel = false,
        IReadOnlyList<string?>? joinModelPaths = null,
        Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0)
        {
            return;
        }

        string? ModelPathAt(int index) => joinModelPaths is not null && index < joinModelPaths.Count ? joinModelPaths[index] : null;

        if (items.Any(i => i.Target is { IsCreate: true }))
        {
            var lines = new List<string> { "About to create report(s):" };
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail("report", "resolving targets")))
            {
                for (var index = 0; index < items.Count; index++)
                {
                    var item = items[index];
                    if (item.Target is not { IsCreate: true } target)
                    {
                        continue;
                    }

                    var workspace = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
                    var name = displayNames is not null && index < displayNames.Count && displayNames[index].Length > 0
                        ? displayNames[index]
                        : item.File is not null ? ReportDefinition.DisplayNameFromPath(item.File)
                        : "Report";
                    var source = item.File is not null ? DisplayFormat.FormatLocalPath(item.File)
                        : item.Origin is not null ? $"origin {ItemNames.OriginRef(client, item.Origin)}"
                        : "?";
                    lines.Add($"  - report '{name}' in {workspace} from {source}");
                    var isPbix = item.File is not null && ReportDefinition.IsPbix(item.File);
                    if (!excludeModel && item.File is not null && !isPbix && ModelPathAt(index) is { } modelPath)
                    {
                        lines.Add($"    + joined semantic model '{PyPath.Name(modelPath)}' ({DisplayFormat.FormatLocalPath(modelPath)})");
                    }
                    else if (!excludeModel && isPbix)
                    {
                        lines.Add("    + embedded semantic model from .pbix");
                    }
                }
            }

            lines.Add("Are you sure?");
            Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
        }

        if (items.Any(i => i.Target is { ItemId: not null }))
        {
            var lines = new List<string> { "About to overwrite remote report(s):" };
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail("report", "resolving targets and impact")))
            {
                for (var index = 0; index < items.Count; index++)
                {
                    var item = items[index];
                    if (item.Target is not { ItemId: { } reportId } target)
                    {
                        continue;
                    }

                    var workspace = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
                    lines.Add($"Deploy/overwrite: report \"{DisplayName(client, target)}\" ({DisplayFormat.FormatGuid(reportId)}) in {workspace}");
                    var modelPath = ModelPathAt(index);
                    var isPbix = item.File is not null && ReportDefinition.IsPbix(item.File);
                    var datasetId = ReportDatasetId(makePowerBi, target.WorkspaceId, reportId);
                    if (excludeModel || (modelPath is null && !isPbix && datasetId is null))
                    {
                        continue;
                    }

                    if (datasetId is not null)
                    {
                        lines.Add($"  also updates semantic model {DisplayFormat.FormatGuid(datasetId)}");
                        var (reportLines, error) = SemanticModelConfirm.BoundReportLines(makePowerBi, target.WorkspaceId, datasetId, excludeId: reportId);
                        if (error is not null)
                        {
                            lines.Add($"  {error}");
                        }
                        else
                        {
                            lines.AddRange(reportLines.Select(line => $"  affects: {line}"));
                        }
                    }
                    else if (modelPath is not null)
                    {
                        lines.Add($"  also updates joined model {DisplayFormat.FormatLocalPath(modelPath)}");
                    }
                    else
                    {
                        lines.Add("  also updates embedded semantic model from .pbix");
                    }
                }
            }

            lines.Add("Are you sure?");
            Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
        }
    }

    /// <summary>Confirm report delete; note the upstream semantic model left behind when known.</summary>
    public static void ConfirmDelete(
        FabricClient client, Func<PowerBiClient> makePowerBi, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0)
        {
            return;
        }

        var lines = new List<string>
        {
            "About to delete report(s).",
            "Deleting a report leaves its semantic model intact:",
        };
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("report", "resolving targets")))
        {
            foreach (var item in items)
            {
                var target = item.Target!;
                var reportId = target.ItemId!;
                var workspace = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
                lines.Add($"Delete: report \"{DisplayName(client, target)}\" ({DisplayFormat.FormatGuid(reportId)}) in {workspace}");
                if (ReportDatasetId(makePowerBi, target.WorkspaceId, reportId) is { } datasetId)
                {
                    var label = datasetId;
                    try
                    {
                        var meta = client.GetItem(target.WorkspaceId, datasetId);
                        if ((ItemNames.Truthy(meta["displayName"]) ?? ItemNames.Truthy(meta["name"]))?.Trim() is { Length: > 0 } modelName)
                        {
                            label = modelName;
                        }
                    }
                    catch (FabricApiException)
                    {
                        // Keep the id.
                    }

                    lines.Add($"  leaves semantic model \"{label}\" ({DisplayFormat.FormatGuid(datasetId)})");
                }
                else
                {
                    lines.Add("  (bound semantic model unknown / unbound)");
                }
            }
        }

        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
    }

    /// <summary>Best-effort Power BI <c>datasetId</c> of a report (null on any failure).</summary>
    public static string? ReportDatasetId(Func<PowerBiClient> makePowerBi, string workspaceId, string reportId)
    {
        try
        {
            return ReportOps.WithPowerBi(null, makePowerBi, pbi => pbi.GetReport(workspaceId, reportId).Text("datasetId"));
        }
#pragma warning disable CA1031 // Confirm must not crash on auth noise (Python catches Exception).
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}
