using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.Notebook;

/// <summary>Notebook <c>--dry-run</c> checks: local files, cells, remote workspaces and items (mirrors <c>validate.run_dry_run</c>).</summary>
public static class NotebookValidate
{
    public static List<CheckResult> RunDryRun(
        CommandMode mode,
        IReadOnlyList<WorkItem> items,
        FabricClient? client,
        bool hasTargets,
        bool hasFiles,
        bool hasOrigins = false,
        IReadOnlyList<int>? cellIndices = null)
    {
        var results = new List<CheckResult>();

        if (hasFiles && mode != CommandMode.Download)
        {
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (item.File is null || !seenFiles.Add(Path.GetFullPath(item.File)))
                {
                    continue;
                }

                NotebookFormat format;
                try
                {
                    format = NotebookDefinition.ValidateLocalNotebook(item.File);
                    results.Add(new CheckResult(
                        true,
                        $"local ok: {DisplayFormat.FormatLocalPath(item.File)} ({NotebookDefinition.FormatForApi(format)})"));
                }
                catch (NotebookDefinitionException exc)
                {
                    results.Add(new CheckResult(false, $"local fail: {DisplayFormat.FormatLocalPath(item.File)} — {exc.Message}"));
                    continue;
                }

                if (cellIndices is not null && format == NotebookFormat.Ipynb)
                {
                    results.Add(CheckLocalCells(item.File, cellIndices));
                }
            }
        }

        if (!hasTargets && !hasOrigins)
        {
            return results;
        }

        if (client is null)
        {
            results.Add(new CheckResult(false, "remote fail: Fabric client is required"));
            return results;
        }

        var seenWorkspaces = new HashSet<string>(StringComparer.Ordinal);
        var seenItems = new HashSet<string>(StringComparer.Ordinal);

        if (hasOrigins)
        {
            foreach (var origin in items.Select(i => i.Origin))
            {
                if (origin?.ItemId is null)
                {
                    continue;
                }

                if (seenWorkspaces.Add(origin.WorkspaceId))
                {
                    results.Add(RemoteChecks.CheckWorkspace(client, origin.WorkspaceId));
                }

                if (seenItems.Add(origin.Label()))
                {
                    results.Add(RemoteChecks.CheckItem(client, origin, mode, role: "origin"));
                }
            }
        }

        if (hasTargets)
        {
            foreach (var item in items)
            {
                var target = item.Target;
                if (target is null)
                {
                    continue;
                }

                if (seenWorkspaces.Add(target.WorkspaceId))
                {
                    results.Add(RemoteChecks.CheckWorkspace(client, target.WorkspaceId));
                }

                if (target.ItemId is null || !seenItems.Add(target.Label()))
                {
                    continue;
                }

                var check = RemoteChecks.CheckItem(client, target, mode, role: "target");
                results.Add(check);
                if (cellIndices is not null && item.File is not null && check.Ok && mode != CommandMode.Delete)
                {
                    results.Add(CheckRemoteCells(client, target, cellIndices));
                }
            }
        }

        return results;
    }

    private static CheckResult CheckLocalCells(string file, IReadOnlyList<int> cellIndices)
    {
        try
        {
            NotebookCells.ValidateCellIndices(NotebookDefinition.ReadIpynb(file), cellIndices, side: "local");
        }
        catch (Exception exc) when (exc is NotebookDefinitionException or CellSelectionException)
        {
            return new CheckResult(false, $"cells fail: {DisplayFormat.FormatLocalPath(file)} — {exc.Message}");
        }

        return new CheckResult(
            true,
            $"cells ok (local): [{NotebookCells.FormatCellIndices(cellIndices)}] in {DisplayFormat.FormatLocalPath(file)}");
    }

    private static CheckResult CheckRemoteCells(FabricClient client, Target target, IReadOnlyList<int> cellIndices)
    {
        var label = DisplayFormat.FormatGuid(target.ItemId!);
        try
        {
            var definition = NotebookOps.GetNotebookDefinition(client, target.WorkspaceId, target.ItemId!, NotebookFormat.Ipynb);
            NotebookCells.ValidateCellIndices(NotebookDefinition.IpynbFromDefinition(definition), cellIndices, side: "remote");
        }
        catch (Exception exc) when (exc is FabricApiException or NotebookDefinitionException or CellSelectionException)
        {
            return new CheckResult(false, $"cells fail: remote {label} — {exc.Message}");
        }

        return new CheckResult(true, $"cells ok (remote): [{NotebookCells.FormatCellIndices(cellIndices)}] in {label}");
    }
}
