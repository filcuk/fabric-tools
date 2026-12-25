using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;

namespace FabricTools.Sync;

/// <summary><c>--dry-run</c> checks for the kinds that only use the Power BI API (mirrors <c>validate.py</c>).</summary>
public static class PowerBiDryRun
{
    /// <summary>Check each local file once, then origin and target workspaces / items.</summary>
    public static List<CheckResult> Run(PowerBiClient? client, PowerBiItemKind kind, SyncRequest req)
    {
        var results = new List<CheckResult>();
        if (req.HasFiles && req.Mode != CommandMode.Download)
        {
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in req.Items.Select(i => i.File).OfType<string>().Where(f => seenFiles.Add(Path.GetFullPath(f))))
            {
                try
                {
                    kind.LocalText(file);
                    results.Add(new CheckResult(true, $"local ok: {DisplayFormat.FormatLocalPath(file)} ({kind.LocalDescription})"));
                }
                catch (Exception exc) when (kind.IsDefinitionError(exc))
                {
                    results.Add(new CheckResult(false, $"local fail: {DisplayFormat.FormatLocalPath(file)} — {exc.Message}"));
                }
            }
        }

        if (!req.HasTargets && !req.HasOrigins)
        {
            return results;
        }

        if (client is null)
        {
            results.Add(new CheckResult(false, "remote fail: Power BI client is required"));
            return results;
        }

        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        var seenItems = new HashSet<string>(StringComparer.Ordinal);
        void Check(Target remote, string role)
        {
            if (seenGroups.Add(remote.WorkspaceId))
            {
                results.Add(PowerBiNames.CheckGroup(client, remote.WorkspaceId));
            }

            if (remote.ItemId is not null && seenItems.Add(remote.Label()))
            {
                results.Add(CheckItem(client, kind, remote, req.Mode, role));
            }
        }

        if (req.HasOrigins)
        {
            foreach (var origin in req.Items.Select(i => i.Origin).OfType<Target>().Where(o => o.ItemId is not null))
            {
                Check(origin, "origin");
            }
        }

        if (req.HasTargets)
        {
            foreach (var target in req.Items.Select(i => i.Target).OfType<Target>())
            {
                Check(target, "target");
            }
        }

        return results;
    }

    private static CheckResult CheckItem(PowerBiClient client, PowerBiItemKind kind, Target target, CommandMode mode, string role)
    {
        var id = DisplayFormat.FormatGuid(target.ItemId!);
        try
        {
            var data = kind.GetMeta(client, target);
            kind.CheckMeta?.Invoke(data, id);
            var name = ItemNames.Truthy(data["name"]) ?? target.ItemId;
            return new CheckResult(true, $"remote ok: {role} {kind.Label} '{name}' ({id}) [{mode.ToWord()}]");
        }
        catch (Exception exc) when (exc is PowerBiApiException || kind.IsDefinitionError(exc))
        {
            return new CheckResult(false, $"remote fail: {role} {id} — {exc.Message}");
        }
    }
}
