using System.Globalization;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Parsing;

namespace FabricTools.Kinds.Pipeline;

/// <summary>Live activity progress of a pipeline run for the spinner (mirrors <c>pipeline/progress.py</c>).</summary>
public static class PipelineProgress
{
    /// <summary>Activity runs are filtered by update time; start a little early so clock skew hides nothing.</summary>
    private static readonly TimeSpan WindowLead = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WindowTail = TimeSpan.FromDays(1);

    /// <summary>
    /// Unique top-level activity names in order. Nested ones (ForEach / If / Until / Switch) may run many times or not at all,
    /// so counting them would give a total that never settles.
    /// </summary>
    public static List<string> TopLevelActivityNames(JsonNode? content) =>
        [.. content.Obj("properties").Arr("activities").Objects()
            .Select(activity => activity.Str("name"))
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// Detail such as <c>3/12 CopyCustomers</c>: started top-level activities, then the latest one in progress at any depth
    /// (else the latest started). <c>null</c> before any activity has run.
    /// </summary>
    public static string? Describe(IReadOnlyList<string> names, IEnumerable<JsonObject> runs)
    {
        var started = runs
            .Where(run => run.Str("activityName") is not null)
            .OrderBy(run => run.Str("activityRunStart") ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        if (started.Count == 0)
        {
            return null;
        }

        var current = (started.LastOrDefault(run => run.Str("status") == "InProgress") ?? started[^1]).Str("activityName");
        if (names.Count == 0)
        {
            return current;
        }

        var seen = started.Select(run => run.Str("activityName")!).ToHashSet(StringComparer.Ordinal);
        return string.Create(CultureInfo.InvariantCulture, $"{names.Count(seen.Contains)}/{names.Count} {current}");
    }

    /// <summary>Poll hook for one run: reads the definition once for the total, then queries activity runs on each call.</summary>
    public static Func<string?> For(FabricClient client, Target target, ItemJobStart job)
    {
        if (string.IsNullOrEmpty(job.JobInstanceId) || target.ItemId is null)
        {
            return () => null;
        }

        var payloads = PipelineDefinition.PartPayloads(PipelineOps.GetDefinition(client, target.WorkspaceId, target.ItemId));
        var names = payloads.TryGetValue(PipelineDefinition.ContentPart, out var bytes) && bytes.Length > 0
            ? TopLevelActivityNames(JsonNode.Parse(bytes))
            : [];
        var updatedAfter = IsoUtc((job.StartedAt?.UtcDateTime ?? DateTime.UtcNow) - WindowLead);
        return () => Describe(
            names,
            client.QueryPipelineActivityRuns(target.WorkspaceId, job.JobInstanceId, updatedAfter, IsoUtc(DateTime.UtcNow + WindowTail)));
    }

    private static string IsoUtc(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}
