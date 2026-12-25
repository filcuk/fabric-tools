using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>Download paths and prompts shared by the kinds that only use the Power BI API (mirrors <c>confirm.py</c>).</summary>
public static class PowerBiConfirm
{
    /// <summary>Normalize explicit download paths, or fill them all from remote names.</summary>
    public static List<WorkItem> ResolveDownloadFiles(PowerBiClient client, PowerBiItemKind kind, IReadOnlyList<WorkItem> items)
    {
        if (items.All(i => i.File is not null))
        {
            return ConfirmText.NormalizeExplicitDownloadFiles(items, kind.EnsurePath);
        }

        if (items.Any(i => i.File is not null))
        {
            throw new InvalidOperationException("download work items must all omit --target path or all provide it");
        }

        using (Busy(kind, "resolving download paths"))
        {
            var names = items.Select(i => i.Target is { } target
                ? PowerBiNames.DisplayName(client, kind, target)
                : kind.DefaultName);
            var paths = LocalPaths.DefaultDownloadPaths(names, kind.Extension);
            return [.. items.Select((item, index) => item with { File = paths[index] })];
        }
    }

    /// <summary>Confirm before overwriting existing local files.</summary>
    public static void ConfirmDownloadOverwrites(
        PowerBiClient client, PowerBiItemKind kind, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        var existing = items.Where(i => i.Target is not null && i.File is not null && ConfirmText.PathExists(i.File)).ToList();
        if (silent || existing.Count == 0)
        {
            return;
        }

        Confirm(
            kind,
            "About to overwrite local path(s):",
            existing.Select(item =>
            {
                var remote = PowerBiNames.ResolveItemName(client, kind, item.Target!);
                var workspace = PowerBiNames.ResolveGroupName(client, item.Target!.WorkspaceId);
                return $"  - local `{DisplayFormat.FormatLocalPath(item.File!)}` <- remote {remote} in {workspace}";
            }),
            getEnv);
    }

    /// <summary>Confirm create, or overwrite of the named remote items.</summary>
    public static void ConfirmDeploy(
        PowerBiClient client,
        PowerBiItemKind kind,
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
                kind,
                $"About to create {kind.Label} item(s):",
                items.Select((item, index) =>
                {
                    var workspace = PowerBiNames.ResolveGroupName(client, item.Target!.WorkspaceId);
                    var name = displayNames is not null && index < displayNames.Count && displayNames[index].Length > 0 ? displayNames[index]
                        : item.File is not null ? kind.NameFromPath(item.File)
                        : item.Origin is not null ? PowerBiNames.ResolveItemName(client, kind, item.Origin)
                        : "(unnamed)";
                    return $"  - '{name}' in {workspace}{SourcePhrase(client, kind, item, " from")}";
                }),
                getEnv);
            return;
        }

        Confirm(
            kind,
            $"About to overwrite remote {kind.Label} item(s):",
            items.Select(item =>
            {
                var workspace = PowerBiNames.ResolveGroupName(client, item.Target!.WorkspaceId);
                return $"  - {PowerBiNames.ResolveItemName(client, kind, item.Target)} in {workspace}{SourcePhrase(client, kind, item, " with")}";
            }),
            getEnv);
    }

    public static void ConfirmDelete(
        PowerBiClient client, PowerBiItemKind kind, IReadOnlyList<WorkItem> items, bool silent, Func<string, string?>? getEnv = null)
    {
        if (silent || items.Count == 0)
        {
            return;
        }

        Confirm(
            kind,
            $"About to delete remote {kind.Label} item(s):",
            items.Select(item =>
            {
                var workspace = PowerBiNames.ResolveGroupName(client, item.Target!.WorkspaceId);
                return $"  - {PowerBiNames.ResolveItemName(client, kind, item.Target)} in {workspace}";
            }),
            getEnv);
    }

    private static string SourcePhrase(PowerBiClient client, PowerBiItemKind kind, WorkItem item, string prefix) =>
        item.File is not null ? $"{prefix} `{DisplayFormat.FormatLocalPath(item.File)}`"
        : item.Origin is not null
            ? $"{prefix} origin {PowerBiNames.ResolveItemName(client, kind, item.Origin)} in {PowerBiNames.ResolveGroupName(client, item.Origin.WorkspaceId)}"
            : string.Empty;

    /// <summary>Resolve <paramref name="itemLines"/> under the spinner, then ask.</summary>
    private static void Confirm(PowerBiItemKind kind, string header, IEnumerable<string> itemLines, Func<string, string?>? getEnv)
    {
        List<string> lines = [header];
        using (Busy(kind, "resolving targets"))
        {
            lines.AddRange(itemLines);
        }

        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: getEnv);
    }

    private static IDisposable Busy(PowerBiItemKind kind, string action) =>
        ActivityStatus.Busy(ActivityStatus.StatusDetail(kind.Label, action));
}
