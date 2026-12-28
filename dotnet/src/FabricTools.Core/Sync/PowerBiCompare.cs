using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Parsing;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>
/// Diff a remote Power BI item against a local file or another remote (mirrors the <c>paginated_report</c> and
/// <c>dataflow_gen1</c> compare modules, whose headers and status lines differ from the Fabric kinds).
/// </summary>
public static class PowerBiCompare
{
    public static List<CompareResult> RunBatch(PowerBiClient client, PowerBiItemKind kind, IReadOnlyList<WorkItem> items)
    {
        var results = new List<CompareResult>();
        foreach (var item in items)
        {
            ActivityStatus.Update(item switch
            {
                { Target: { } target, File: { } file } => $"Comparing {target.Label()} <-> {PyPath.Normalize(file)}...",
                { Target: { } target, Origin: { } origin } => $"Comparing {target.Label()} <-> origin {origin.Label()}...",
                _ => $"Comparing {kind.Label}...",
            });
            results.Add(Compare(client, kind, item));
        }

        return results;
    }

    public static CompareResult Compare(PowerBiClient client, PowerBiItemKind kind, WorkItem item)
    {
        if (item.Target?.ItemId is null)
        {
            return new CompareResult(false, false, "compare", Error: "compare requires workspace:artifact target");
        }

        var target = item.Target;
        if (item.File is null && item.Origin is null)
        {
            return new CompareResult(
                false, false, "compare", Error: "compare requires a local path or remote --origin", TargetRef: target.Label());
        }

        if (item.File is not null && item.Origin is not null)
        {
            return new CompareResult(
                false,
                false,
                "compare",
                Error: "compare cannot mix a local path and a remote --origin",
                LocalName: PyPath.Name(item.File),
                TargetRef: target.Label());
        }

        return item.Origin is not null ? OriginToTarget(client, kind, item.Origin, target) : FileToTarget(client, kind, item.File!, target);
    }

    private static CompareResult FileToTarget(PowerBiClient client, PowerBiItemKind kind, string file, Target target)
    {
        var localPath = PyPath.Normalize(file);
        var localName = PyPath.Name(localPath);
        var targetRef = target.Label();
        string local;
        try
        {
            local = kind.LocalText(localPath);
        }
        catch (Exception exc) when (kind.IsDefinitionError(exc))
        {
            return new CompareResult(false, false, localPath, Error: exc.Message, LocalName: localName, TargetRef: targetRef);
        }

        var remoteName = ItemName(client, kind, target);
        var header = $"remote {remoteName} in {GroupName(client, target.WorkspaceId)}  vs  local `{localPath}`";
        string remote;
        try
        {
            remote = kind.RemoteText(client, target);
        }
        catch (Exception exc) when (exc is PowerBiApiException || kind.IsDefinitionError(exc))
        {
            return FetchFailed(header, exc, remoteName, localName, targetRef);
        }

        return TextCompare.DiffTexts(header, remote, local, $"remote:{targetRef}", $"local:{localPath}", remoteName, localName, targetRef);
    }

    private static CompareResult OriginToTarget(PowerBiClient client, PowerBiItemKind kind, Target origin, Target target)
    {
        var remoteName = ItemName(client, kind, target);
        var localName = ItemName(client, kind, origin);
        var targetRef = target.Label();
        var originWorkspace = GroupName(client, origin.WorkspaceId);
        var targetWorkspace = GroupName(client, target.WorkspaceId);
        var header = $"origin {localName} in {originWorkspace}  vs  target {remoteName} in {targetWorkspace}";
        string originText;
        string targetText;
        try
        {
            originText = kind.RemoteText(client, origin);
            targetText = kind.RemoteText(client, target);
        }
        catch (Exception exc) when (exc is PowerBiApiException || kind.IsDefinitionError(exc))
        {
            return FetchFailed(header, exc, remoteName, localName, targetRef);
        }

        return TextCompare.DiffTexts(header, targetText, originText, $"target:{targetRef}", $"origin:{origin.Label()}", remoteName, localName, targetRef);
    }

    private static CompareResult FetchFailed(string header, Exception exc, string remoteName, string localName, string targetRef) => new(
        false,
        false,
        header,
        Error: $"failed to fetch remote definition: {exc.Message}",
        RemoteName: remoteName,
        LocalName: localName,
        TargetRef: targetRef);

    /// <summary>Plain workspace name for the diff header (the id when the lookup fails).</summary>
    private static string GroupName(PowerBiClient client, string groupId)
    {
        try
        {
            var data = client.GetGroup(groupId);
            return ItemNames.Truthy(data["name"]) ?? ItemNames.Truthy(data["displayName"]) ?? groupId;
        }
        catch (PowerBiApiException)
        {
            return groupId;
        }
    }

    private static string ItemName(PowerBiClient client, PowerBiItemKind kind, Target target)
    {
        try
        {
            return ItemNames.Truthy(kind.GetMeta(client, target)["name"]) ?? target.ItemId!;
        }
        catch (PowerBiApiException)
        {
            return target.ItemId!;
        }
    }
}
