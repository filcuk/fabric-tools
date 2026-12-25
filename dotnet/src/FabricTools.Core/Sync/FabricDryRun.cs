using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Kinds;
using FabricTools.Parsing;

namespace FabricTools.Sync;

/// <summary>
/// <c>--dry-run</c> checks for a Fabric folder kind: each local path once, then origin and target workspaces / items
/// (mirrors the <c>run_dry_run_&lt;kind&gt;</c> functions in <c>validate.py</c>).
/// </summary>
public static class FabricDryRun
{
    /// <summary>
    /// <paramref name="validateLocal"/> validates one path and returns its <c>local ok</c> description (e.g. <c>Dataflow folder</c>);
    /// exceptions matching <paramref name="isDefinitionError"/> become <c>local fail</c> lines.
    /// </summary>
    public static List<CheckResult> Run(
        CommandMode mode,
        IReadOnlyList<WorkItem> items,
        FabricClient? client,
        bool hasTargets,
        bool hasFiles,
        bool hasOrigins,
        FabricItemKind kind,
        Func<string, string> validateLocal,
        Func<Exception, bool> isDefinitionError,
        string kindLabel)
    {
        var results = new List<CheckResult>();
        if (hasFiles && mode != CommandMode.Download)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in items.Select(i => i.File).OfType<string>())
            {
                if (!seen.Add(Path.GetFullPath(file)))
                {
                    continue;
                }

                try
                {
                    var description = validateLocal(file);
                    results.Add(new CheckResult(true, $"local ok: {DisplayFormat.FormatLocalPath(file)} ({description})"));
                }
                catch (Exception exc) when (isDefinitionError(exc))
                {
                    results.Add(new CheckResult(false, $"local fail: {DisplayFormat.FormatLocalPath(file)} — {exc.Message}"));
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
        void Check(Target remote, string role)
        {
            if (seenWorkspaces.Add(remote.WorkspaceId))
            {
                results.Add(RemoteChecks.CheckWorkspace(client, remote.WorkspaceId));
            }

            if (remote.ItemId is not null && seenItems.Add(remote.Label()))
            {
                results.Add(RemoteChecks.CheckItem(client, remote, mode, role, kind.ItemType, kindLabel));
            }
        }

        if (hasOrigins)
        {
            foreach (var origin in items.Select(i => i.Origin).OfType<Target>().Where(o => o.ItemId is not null))
            {
                Check(origin, "origin");
            }
        }

        if (hasTargets)
        {
            foreach (var target in items.Select(i => i.Target).OfType<Target>())
            {
                Check(target, "target");
            }
        }

        return results;
    }
}
