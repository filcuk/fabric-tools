using FabricTools.Clients;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.Notebook;

/// <summary>Notebook download paths and overwrite / create / delete prompts (mirrors the notebook parts of <c>confirm.py</c>).</summary>
public static class NotebookConfirm
{
    public static readonly FabricItemKind Kind = new("Notebook", "notebooks", "notebook", "Notebook", "notebook", "notebook(s)", "Notebook");

    /// <summary>Fill missing download destinations from remote display names (<c>.ipynb</c>).</summary>
    public static List<WorkItem> ResolveDownloadFiles(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricConfirm.ResolveDownloadFiles(client, Kind, items, ".ipynb", NotebookDefinition.EnsureNotebookPath);

    public static void ConfirmDownloadOverwrites(FabricClient client, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null) =>
        FabricConfirm.ConfirmDownloadOverwrites(client, Kind, items, silent, getEnv);

    public static void ConfirmDeployActions(
        FabricClient client,
        IReadOnlyList<WorkItem> items,
        bool silent,
        IReadOnlyList<string>? displayNames = null,
        IReadOnlyList<int>? cellIndices = null,
        string? guidMapLine = null,
        Func<string, string?>? getEnv = null) =>
        FabricConfirm.ConfirmDeploy(
            client,
            Kind,
            items,
            silent,
            FabricConfirm.FileName,
            displayNames,
            guidMapLine,
            overwriteHeader: cellIndices is not null
                ? $"About to overwrite cell(s) [{NotebookCells.FormatCellIndices(cellIndices)}] in remote notebook:"
                : null,
            getEnv: getEnv);

    public static void ConfirmDeleteActions(FabricClient client, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null) =>
        FabricConfirm.ConfirmDelete(client, Kind, items, silent, getEnv);
}
