using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.SemanticModel;

/// <summary>Semantic model download paths and prompts with the bound-report impact list (mirrors <c>confirm.py</c>).</summary>
public static class SemanticModelConfirm
{
    /// <summary>Fabric display name of a semantic model target (item id on failure, <c>SemanticModel</c> without one).</summary>
    public static string DisplayName(FabricClient client, Target target) =>
        target.ItemId is null ? "SemanticModel" : ItemNames.ItemDisplayName(client, target);

    /// <summary>Fill missing download destinations from remote names (<c>.SemanticModel</c>).</summary>
    public static List<WorkItem> ResolveDownloadFiles(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricConfirm.ResolveDownloadFiles(client, SemanticModelOps.Kind, items, ".SemanticModel", SemanticModelDefinition.DetectPath);

    /// <summary>Confirm before overwriting existing local semantic model folders.</summary>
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
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("semantic-model", "resolving targets")))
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

    /// <summary>
    /// Best-effort <c>report "Name" (shortid)</c> lines for reports bound to a model, or an error note when the Power BI list
    /// cannot be loaded. Reports with id <paramref name="excludeId"/> are skipped.
    /// </summary>
    public static (List<string> Lines, string? ErrorNote) BoundReportLines(
        Func<PowerBiClient> makePowerBi, string workspaceId, string semanticModelId, string? excludeId = null)
    {
        IReadOnlyList<System.Text.Json.Nodes.JsonObject> reports;
        try
        {
            using var pbi = makePowerBi();
            pbi.EnsureAuthenticated();
            reports = pbi.ReportsBoundToDataset(workspaceId, semanticModelId);
        }
#pragma warning disable CA1031 // Confirm must not crash on auth noise (Python catches Exception).
        catch (Exception exc)
#pragma warning restore CA1031
        {
            return ([], $"(could not list dependent reports: {exc.Message})");
        }

        var lines = new List<string>();
        foreach (var report in reports)
        {
            var id = report.Text("id") ?? string.Empty;
            if (!string.IsNullOrEmpty(excludeId) && id == excludeId)
            {
                continue;
            }

            var name = ItemNames.Truthy(report["name"]) ?? ItemNames.Truthy(report["displayName"]) ?? id;
            lines.Add($"report \"{name}\" ({DisplayFormat.FormatGuid(id)})");
        }

        return (lines, null);
    }

    /// <summary>Confirm create, then overwrite (with the bound-report impact list) of remote semantic models.</summary>
    public static void ConfirmDeploy(
        FabricClient client,
        Func<PowerBiClient> makePowerBi,
        IReadOnlyList<WorkItem> items,
        bool silent,
        IReadOnlyList<string>? displayNames = null,
        Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0)
        {
            return;
        }

        var hasCreates = items.Any(i => i.Target is { IsCreate: true });
        var overwrites = items.Where(i => i.Target is { ItemId: not null }).ToList();
        if (hasCreates)
        {
            var lines = new List<string> { "About to create semantic model(s):" };
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail("semantic-model", "resolving targets")))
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
                        : item.File is not null ? SemanticModelDefinition.DisplayNameFromPath(item.File)
                        : "SemanticModel";
                    var source = item.File is not null ? DisplayFormat.FormatLocalPath(item.File)
                        : item.Origin is not null ? $"origin {ItemNames.OriginRef(client, item.Origin)}"
                        : "?";
                    lines.Add($"  - '{name}' in {workspace} from {source}");
                }
            }

            lines.Add("Are you sure?");
            Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
        }

        if (overwrites.Count > 0)
        {
            var lines = new List<string>
            {
                "About to overwrite remote semantic model(s).",
                "Other reports bound to these models may be affected:",
            };
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail("semantic-model", "resolving targets and impact")))
            {
                foreach (var item in overwrites)
                {
                    AddImpact(lines, client, makePowerBi, item.Target!, "Deploy/overwrite", "(no other reports found in this workspace)", "affects");
                }
            }

            lines.Add("Are you sure?");
            Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
        }
    }

    /// <summary>Confirm semantic model delete; list the dependent reports the service removes with it.</summary>
    public static void ConfirmDelete(
        FabricClient client, Func<PowerBiClient> makePowerBi, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0)
        {
            return;
        }

        var lines = new List<string>
        {
            "About to delete semantic model(s).",
            "Fabric deletes upstream models and destroys dependent reports:",
        };
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("semantic-model", "resolving targets and dependents")))
        {
            foreach (var item in items)
            {
                AddImpact(lines, client, makePowerBi, item.Target!, "Delete", "(no dependent reports found in this workspace)", "also deletes");
            }
        }

        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
    }

    private static void AddImpact(
        List<string> lines, FabricClient client, Func<PowerBiClient> makePowerBi, Target target, string action, string none, string verb)
    {
        var workspace = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
        var name = DisplayName(client, target);
        var modelId = target.ItemId!;
        lines.Add($"{action}: semantic model \"{name}\" ({DisplayFormat.FormatGuid(modelId)}) in {workspace}");
        var (reportLines, error) = BoundReportLines(makePowerBi, target.WorkspaceId, modelId);
        if (error is not null)
        {
            lines.Add($"  {error}");
        }
        else if (reportLines.Count == 0)
        {
            lines.Add($"  {none}");
        }
        else
        {
            lines.AddRange(reportLines.Select(line => $"  {verb}: {line}"));
        }
    }
}
