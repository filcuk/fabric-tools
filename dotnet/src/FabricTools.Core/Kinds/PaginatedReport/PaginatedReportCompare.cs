using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.PaginatedReport;

/// <summary>Diff a remote paginated report against a local <c>.rdl</c> or another remote (mirrors <c>paginated_report/compare.py</c>).</summary>
public static class PaginatedReportCompare
{
    public static List<CompareResult> RunCompareBatch(PowerBiClient client, IReadOnlyList<WorkItem> items)
    {
        var results = new List<CompareResult>();
        foreach (var item in items)
        {
            ActivityStatus.Update(item switch
            {
                { Target: { } target, File: { } file } => $"Comparing {target.Label()} <-> {PyPath.Normalize(file)}...",
                { Target: { } target, Origin: { } origin } => $"Comparing {target.Label()} <-> origin {origin.Label()}...",
                _ => "Comparing paginated-report...",
            });
            results.Add(Compare(client, item));
        }

        return results;
    }

    public static CompareResult Compare(PowerBiClient client, WorkItem item)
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

        return item.Origin is not null ? OriginToTarget(client, item.Origin, target) : FileToTarget(client, item.File!, target);
    }

    private static CompareResult FileToTarget(PowerBiClient client, string file, Target target)
    {
        var localPath = PyPath.Normalize(file);
        var localName = PyPath.Name(localPath);
        var targetRef = target.Label();
        byte[] local;
        try
        {
            local = PaginatedReportDefinition.LoadRdl(localPath);
        }
        catch (PaginatedReportDefinitionException exc)
        {
            return new CompareResult(false, false, localPath, Error: exc.Message, LocalName: localName, TargetRef: targetRef);
        }

        var remoteName = ReportName(client, target);
        var header = $"remote {remoteName} in {GroupName(client, target.WorkspaceId)}  vs  local `{localPath}`";
        byte[] remote;
        try
        {
            remote = Fetch(client, target);
        }
        catch (Exception exc) when (exc is PowerBiApiException or PaginatedReportDefinitionException)
        {
            return FetchFailed(header, exc, remoteName, localName, targetRef);
        }

        return Diff(header, remote, local, $"remote:{targetRef}", $"local:{localPath}", remoteName, localName, targetRef);
    }

    private static CompareResult OriginToTarget(PowerBiClient client, Target origin, Target target)
    {
        var remoteName = ReportName(client, target);
        var localName = ReportName(client, origin);
        var targetRef = target.Label();
        var originWorkspace = GroupName(client, origin.WorkspaceId);
        var targetWorkspace = GroupName(client, target.WorkspaceId);
        var header = $"origin {localName} in {originWorkspace}  vs  target {remoteName} in {targetWorkspace}";
        byte[] originRdl;
        byte[] targetRdl;
        try
        {
            originRdl = Fetch(client, origin);
            targetRdl = Fetch(client, target);
        }
        catch (Exception exc) when (exc is PowerBiApiException or PaginatedReportDefinitionException)
        {
            return FetchFailed(header, exc, remoteName, localName, targetRef);
        }

        return Diff(header, targetRdl, originRdl, $"target:{targetRef}", $"origin:{origin.Label()}", remoteName, localName, targetRef);
    }

    private static CompareResult Diff(
        string header, byte[] left, byte[] right, string leftLabel, string rightLabel, string remoteName, string localName, string targetRef) =>
        TextCompare.DiffTexts(
            header,
            PaginatedReportDefinition.ToDiffText(left),
            PaginatedReportDefinition.ToDiffText(right),
            leftLabel,
            rightLabel,
            remoteName,
            localName,
            targetRef);

    private static CompareResult FetchFailed(string header, Exception exc, string remoteName, string localName, string targetRef) => new(
        false,
        false,
        header,
        Error: $"failed to fetch remote definition: {exc.Message}",
        RemoteName: remoteName,
        LocalName: localName,
        TargetRef: targetRef);

    private static byte[] Fetch(PowerBiClient client, Target target)
    {
        var label = target.Label();
        PaginatedReportDefinition.EnsurePaginatedReport(client.GetReport(target.WorkspaceId, target.ItemId!), label);
        return PaginatedReportDefinition.ValidateBytes(client.ExportReportDefinition(target.WorkspaceId, target.ItemId!), label);
    }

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

    private static string ReportName(PowerBiClient client, Target target)
    {
        try
        {
            return ItemNames.Truthy(client.GetReport(target.WorkspaceId, target.ItemId!)["name"]) ?? target.ItemId!;
        }
        catch (PowerBiApiException)
        {
            return target.ItemId!;
        }
    }
}
