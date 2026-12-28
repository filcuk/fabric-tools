using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;

namespace FabricTools.Sync;

/// <summary>Shared confirm-prompt pieces for the Fabric kinds (mirrors helpers in <c>confirm.py</c>).</summary>
public static class ConfirmText
{
    /// <summary><c> from `path`</c> / <c> from origin Name (id, type=…) in WS (id)</c>; empty when neither.</summary>
    public static string SourcePhraseFabric(FabricClient client, WorkItem item, string prefix = " from")
    {
        if (item.File is not null)
        {
            return $"{prefix} `{DisplayFormat.FormatLocalPath(item.File)}`";
        }

        if (item.Origin is not null)
        {
            var name = ItemNames.ResolveItemName(client, item.Origin);
            var workspace = ItemNames.ResolveWorkspaceName(client, item.Origin.WorkspaceId);
            return $"{prefix} origin {name} in {workspace}";
        }

        return string.Empty;
    }

    /// <summary>Apply <paramref name="normalize"/> to each explicit local download path.</summary>
    public static List<WorkItem> NormalizeExplicitDownloadFiles(IEnumerable<WorkItem> items, Func<string, string> normalize) =>
        [.. items.Select(item => item with { File = item.File is null ? null : normalize(item.File) })];

    /// <summary>Like <c>Path.exists()</c>: file or directory.</summary>
    public static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);
}
