using System.Globalization;
using System.Text.Json.Nodes;
using FabricTools.Clients;

namespace FabricTools.Sync;

/// <summary>One past or ongoing run, from a Fabric job instance or a Power BI refresh history entry.</summary>
public sealed record ItemJobRun(
    string? Id,
    string Status,
    string? Type,
    string? Trigger,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    string? Error)
{
    private static readonly HashSet<string> FinishedStatuses =
        new(StringComparer.Ordinal) { "Completed", "Failed", "Cancelled", "Canceled", "Deduped", "Disabled", "TimedOut" };

    /// <summary>Queued or running. The services may add statuses, so an unfamiliar one is active until it has an end time.</summary>
    public bool IsActive => Status is "InProgress" or "NotStarted" || (End is null && !FinishedStatuses.Contains(Status));

    /// <summary>Fabric job instance (<c>…/jobs/instances</c>).</summary>
    public static ItemJobRun FromJobInstance(JsonObject payload)
    {
        var reason = payload.Obj("failureReason");
        return new ItemJobRun(
            payload.Text("id"),
            payload.Text("status") ?? "Unknown",
            payload.Text("jobType"),
            payload.Text("invokeType"),
            ParseUtc(payload.Str("startTimeUtc")),
            ParseUtc(payload.Str("endTimeUtc")),
            reason.Text("message") ?? reason.Text("errorCode"));
    }

    /// <summary>Power BI refresh history entry; <c>Unknown</c> without an end time is a refresh in progress.</summary>
    public static ItemJobRun FromDatasetRefresh(JsonObject entry)
    {
        var end = ParseUtc(entry.Str("endTime"));
        var status = entry.Text("status") ?? "Unknown";
        var (code, description) = PowerBiClient.RefreshError(entry);
        return new ItemJobRun(
            entry.Text("requestId"),
            status == "Unknown" && end is null ? "InProgress" : status,
            "Refresh",
            entry.Text("refreshType"),
            ParseUtc(entry.Str("startTime")),
            end,
            description ?? code);
    }

    /// <summary>Newest first; a run without a start time is queued, so it leads. The services do not document their order.</summary>
    public static List<ItemJobRun> NewestFirst(IEnumerable<ItemJobRun> runs) =>
        [.. runs.OrderByDescending(run => run.Start ?? DateTimeOffset.MaxValue)];

    /// <summary>Service times are UTC, with or without a <c>Z</c>; year 1 is an unset value.</summary>
    private static DateTimeOffset? ParseUtc(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) && value.Year > 1 ? value : null;
}
