using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Display;
using FabricTools.Kinds;
using FabricTools.Parsing;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>Download paths and overwrite / create / delete prompts shared by the Fabric kinds (mirrors <c>confirm.py</c>).</summary>
public static class FabricConfirm
{
    /// <summary>
    /// Normalize explicit download paths with <paramref name="normalize"/>, or fill them all from remote display names
    /// plus <paramref name="extension"/>. Mixing explicit and default paths is an error.
    /// </summary>
    public static List<WorkItem> ResolveDownloadFiles(
        FabricClient client,
        FabricItemKind kind,
        IReadOnlyList<WorkItem> items,
        string extension,
        Func<string, string> normalize)
    {
        if (items.Count == 0)
        {
            return [.. items];
        }

        if (items.All(i => i.File is not null))
        {
            return ConfirmText.NormalizeExplicitDownloadFiles(items, normalize);
        }

        if (items.Any(i => i.File is not null))
        {
            throw new InvalidOperationException("download work items must all omit --target path or all provide it");
        }

        using (ActivityStatus.Busy(ActivityStatus.StatusDetail(kind.StatusLabel, "resolving download paths")))
        {
            var names = items.Select(i => i.Target is { ItemId: not null } t ? ItemNames.ItemDisplayName(client, t) : kind.DefaultName);
            var paths = LocalPaths.DefaultDownloadPaths(names, extension);
            return [.. items.Select((item, index) => item with { File = paths[index] })];
        }
    }

    /// <summary>Confirm before overwriting existing local paths.</summary>
    public static void ConfirmDownloadOverwrites(
        FabricClient client, FabricItemKind kind, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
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
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail(kind.StatusLabel, "resolving targets")))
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

    /// <summary>
    /// Confirm create (<c>About to create {plural}:</c>) or overwrite before deploy. <paramref name="nameFromPath"/> names a
    /// local create when no display name is set; <paramref name="overwriteHeader"/> replaces the overwrite heading;
    /// <paramref name="notes"/> (given whether this is a create) precede the GUID-map line; <paramref name="extraLines"/> follow it.
    /// </summary>
    public static void ConfirmDeploy(
        FabricClient client,
        FabricItemKind kind,
        IReadOnlyList<WorkItem> items,
        bool silent,
        Func<string, string> nameFromPath,
        IReadOnlyList<string>? displayNames = null,
        string? guidMapLine = null,
        IReadOnlyList<string>? extraLines = null,
        string? overwriteHeader = null,
        Func<string, string?>? getEnv = null,
        Func<bool, IReadOnlyList<string>>? notes = null)
    {
        if (silent || items.Count == 0 || items[0].Target is not { } first)
        {
            return;
        }

        List<string> lines;
        if (first.IsCreate)
        {
            lines = [$"About to create {kind.Plural}:"];
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail(kind.StatusLabel, "resolving targets")))
            {
                for (var index = 0; index < items.Count; index++)
                {
                    var item = items[index];
                    var workspace = ItemNames.ResolveWorkspaceName(client, item.Target!.WorkspaceId);
                    var name = displayNames is not null && index < displayNames.Count && displayNames[index].Length > 0
                        ? displayNames[index]
                        : item.File is not null ? nameFromPath(item.File)
                        : item.Origin is not null ? ItemNames.ResolveItemName(client, item.Origin)
                        : "(unnamed)";
                    lines.Add($"  - '{name}' in {workspace}{ConfirmText.SourcePhraseFabric(client, item)}");
                }
            }
        }
        else
        {
            lines = [overwriteHeader ?? $"About to overwrite remote {kind.Plural}:"];
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail(kind.StatusLabel, "resolving targets")))
            {
                foreach (var item in items)
                {
                    var workspace = ItemNames.ResolveWorkspaceName(client, item.Target!.WorkspaceId);
                    var remote = ItemNames.ResolveItemName(client, item.Target!);
                    lines.Add($"  - {remote} in {workspace}{ConfirmText.SourcePhraseFabric(client, item, " with")}");
                }
            }
        }

        if (notes is not null)
        {
            lines.AddRange(notes(first.IsCreate));
        }

        if (!string.IsNullOrEmpty(guidMapLine))
        {
            lines.Add(guidMapLine);
        }

        lines.AddRange(extraLines ?? []);
        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
    }

    /// <summary>Confirm soft-delete of remote items (<c>About to delete remote {plural}:</c>).</summary>
    public static void ConfirmDelete(
        FabricClient client, FabricItemKind kind, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0)
        {
            return;
        }

        var lines = new List<string> { $"About to delete remote {kind.Plural}:" };
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail(kind.StatusLabel, "resolving targets")))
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

    /// <summary>Notebook create names a local file by its file name (with extension), unlike folder kinds.</summary>
    public static string FileName(string path) => PyPath.Name(path);
}
