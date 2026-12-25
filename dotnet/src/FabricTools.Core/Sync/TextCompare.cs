using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Kinds;
using FabricTools.Parsing;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>
/// Text-diff compare for Fabric folder kinds: the target's stable diff text vs a local folder's or an origin's
/// (mirrors the <c>compare.py</c> modules built on <c>difflib.unified_diff</c>).
/// </summary>
public static class TextCompare
{
    /// <summary>Hooks: local diff text (validates the path), remote diff text, and which exceptions are definition errors.</summary>
    public sealed record Hooks(
        Func<string, string> LocalText,
        Func<string, string, string> RemoteText,
        Func<Exception, bool> IsDefinitionError);

    public static List<CompareResult> RunBatch(FabricClient client, FabricItemKind kind, IReadOnlyList<WorkItem> items, Hooks hooks)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<CompareResult>();
        foreach (var item in items)
        {
            var label = item.Target is { ItemId: not null } t ? ItemNames.ItemDisplayName(client, t) : null;
            progress.Advance(ActivityStatus.StatusDetail(kind.StatusLabel, "comparing", label));
            results.Add(Compare(client, item, hooks));
        }

        return results;
    }

    /// <summary>Diff the target against a local path or another remote.</summary>
    public static CompareResult Compare(FabricClient client, WorkItem item, Hooks hooks)
    {
        if (item.Target?.ItemId is null)
        {
            return new CompareResult(false, false, "compare", Error: "compare requires workspace:artifact target");
        }

        if (item.File is null && item.Origin is null)
        {
            return new CompareResult(
                false, false, "compare", Error: "compare requires a local path or remote --origin", TargetRef: item.Target.Label());
        }

        if (item.File is not null && item.Origin is not null)
        {
            return new CompareResult(
                false, false, "compare", Error: "compare cannot mix a local path and a remote --origin", TargetRef: item.Target.Label());
        }

        return item.Origin is not null ? OriginToTarget(client, item, hooks) : FileToTarget(client, item, hooks);
    }

    private static CompareResult FileToTarget(FabricClient client, WorkItem item, Hooks hooks)
    {
        var target = item.Target!;
        var localPath = PyPath.Normalize(item.File!);
        var localName = PyPath.Name(localPath);
        var targetRef = target.Label();
        string localText;
        try
        {
            localText = hooks.LocalText(localPath);
        }
        catch (Exception exc) when (hooks.IsDefinitionError(exc))
        {
            return new CompareResult(false, false, localPath, Error: exc.Message, LocalName: localName, TargetRef: targetRef);
        }

        var remoteName = ItemNames.ItemDisplayName(client, target);
        var workspace = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
        var header = $"remote {remoteName} in {workspace}  vs  local `{localPath}`";
        string remoteText;
        try
        {
            remoteText = hooks.RemoteText(target.WorkspaceId, target.ItemId!);
        }
        catch (Exception exc) when (exc is FabricApiException || hooks.IsDefinitionError(exc))
        {
            return new CompareResult(
                false, false, header, Error: $"failed to fetch remote definition: {exc.Message}",
                RemoteName: remoteName, LocalName: localName, TargetRef: targetRef);
        }

        return DiffTexts(header, remoteText, localText, $"remote:{targetRef}", $"local:{localPath}", remoteName, localName, targetRef);
    }

    private static CompareResult OriginToTarget(FabricClient client, WorkItem item, Hooks hooks)
    {
        var target = item.Target!;
        var origin = item.Origin!;
        var remoteName = ItemNames.ItemDisplayName(client, target);
        var localName = ItemNames.ItemDisplayName(client, origin);
        var targetRef = target.Label();
        var originWs = ItemNames.ResolveWorkspaceName(client, origin.WorkspaceId);
        var targetWs = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
        var header = $"origin {localName} in {originWs}  vs  target {remoteName} in {targetWs}";
        string originText;
        string targetText;
        try
        {
            originText = hooks.RemoteText(origin.WorkspaceId, origin.ItemId!);
            targetText = hooks.RemoteText(target.WorkspaceId, target.ItemId!);
        }
        catch (Exception exc) when (exc is FabricApiException || hooks.IsDefinitionError(exc))
        {
            return new CompareResult(
                false, false, header, Error: $"failed to fetch remote definition: {exc.Message}",
                RemoteName: remoteName, LocalName: localName, TargetRef: targetRef);
        }

        return DiffTexts(
            header, targetText, originText, $"target:{targetRef}", $"origin:{origin.Label()}", remoteName, localName, targetRef);
    }

    /// <summary>Identical, or a unified diff of the two texts (Python <c>splitlines(keepends=True)</c>).</summary>
    public static CompareResult DiffTexts(
        string header,
        string leftText,
        string rightText,
        string leftLabel,
        string rightLabel,
        string remoteName = "-",
        string localName = "-",
        string targetRef = "-")
    {
        if (leftText == rightText)
        {
            return new CompareResult(true, true, header, RemoteName: remoteName, LocalName: localName, TargetRef: targetRef);
        }

        var diff = string.Concat(PyDifflib.UnifiedDiff(
            PyText.SplitLines(leftText, keepEnds: true), PyText.SplitLines(rightText, keepEnds: true), leftLabel, rightLabel));
        return new CompareResult(true, false, header, diff, RemoteName: remoteName, LocalName: localName, TargetRef: targetRef);
    }
}
