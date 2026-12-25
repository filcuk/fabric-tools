using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.Notebook;

/// <summary>Notebook download paths and overwrite / create / delete prompts (mirrors the notebook parts of <c>confirm.py</c>).</summary>
public static class NotebookConfirm
{
    /// <summary>Fill missing download destinations from remote display names (<c>.ipynb</c>).</summary>
    public static List<WorkItem> ResolveDownloadFiles(FabricClient client, IReadOnlyList<WorkItem> items)
    {
        if (items.Count == 0)
        {
            return [.. items];
        }

        if (items.All(i => i.File is not null))
        {
            return ConfirmText.NormalizeExplicitDownloadFiles(items, NotebookDefinition.EnsureNotebookPath);
        }

        if (items.Any(i => i.File is not null))
        {
            throw new InvalidOperationException("download work items must all omit --target path or all provide it");
        }

        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("notebook", "resolving download paths")))
        {
            var names = items.Select(i => i.Target is not null ? ItemNames.NotebookDisplayName(client, i.Target) : "Notebook");
            var paths = LocalPaths.DefaultDownloadPaths(names, ".ipynb");
            return [.. items.Select((item, index) => item with { File = paths[index] })];
        }
    }

    public static void ConfirmDownloadOverwrites(FabricClient client, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        if (silent)
        {
            return;
        }

        var existing = items.Where(i => i.Target is not null && i.File is not null && ConfirmText.PathExists(i.File)).ToList();
        if (existing.Count == 0)
        {
            return;
        }

        var lines = new List<string> { "About to overwrite local path(s):" };
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("notebook", "resolving targets")))
        {
            foreach (var item in existing)
            {
                var remote = ItemNames.ResolveItemName(client, item.Target!);
                var workspace = ItemNames.ResolveWorkspaceName(client, item.Target!.WorkspaceId);
                lines.Add($"  - local `{DisplayFormat.FormatLocalPath(item.File!)}` <- remote {remote} in {workspace}");
            }
        }

        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
    }

    public static void ConfirmDeployActions(
        FabricClient client,
        IReadOnlyList<WorkItem> items,
        bool silent,
        IReadOnlyList<string>? displayNames = null,
        IReadOnlyList<int>? cellIndices = null,
        string? guidMapLine = null,
        Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0 || items[0].Target is not { } first)
        {
            return;
        }

        List<string> lines;
        if (first.IsCreate)
        {
            lines = ["About to create notebook(s):"];
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail("notebook", "resolving targets")))
            {
                for (var index = 0; index < items.Count; index++)
                {
                    var item = items[index];
                    var workspace = ItemNames.ResolveWorkspaceName(client, item.Target!.WorkspaceId);
                    string? name = displayNames is not null && index < displayNames.Count && displayNames[index].Length > 0
                        ? displayNames[index]
                        : null;
                    name ??= item.File is not null ? PyPath.Name(item.File)
                        : item.Origin is not null ? ItemNames.ResolveItemName(client, item.Origin)
                        : "(unnamed)";
                    lines.Add($"  - '{name}' in {workspace}{ConfirmText.SourcePhraseFabric(client, item)}");
                }
            }
        }
        else
        {
            lines = [cellIndices is not null
                ? $"About to overwrite cell(s) [{NotebookCells.FormatCellIndices(cellIndices)}] in remote notebook:"
                : "About to overwrite remote notebook(s):"];
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail("notebook", "resolving targets")))
            {
                foreach (var item in items)
                {
                    var workspace = ItemNames.ResolveWorkspaceName(client, item.Target!.WorkspaceId);
                    var remote = ItemNames.ResolveItemName(client, item.Target!);
                    lines.Add($"  - {remote} in {workspace}{ConfirmText.SourcePhraseFabric(client, item, " with")}");
                }
            }
        }

        if (!string.IsNullOrEmpty(guidMapLine))
        {
            lines.Add(guidMapLine);
        }

        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
    }

    public static void ConfirmDeleteActions(FabricClient client, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0)
        {
            return;
        }

        var lines = new List<string> { "About to delete remote notebook(s):" };
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("notebook", "resolving targets")))
        {
            foreach (var item in items)
            {
                var workspace = ItemNames.ResolveWorkspaceName(client, item.Target!.WorkspaceId);
                var remote = ItemNames.ResolveItemName(client, item.Target!);
                lines.Add($"  - {remote} in {workspace}");
            }
        }

        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
    }
}
