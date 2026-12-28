using System.Diagnostics.CodeAnalysis;

namespace FabricTools.Clients;

/// <summary>
/// Long-running operation statuses (<c>/operations/{id}</c> and LRO <c>Location</c> URLs). Kept apart from
/// <see cref="JobStatus"/>: a job never reports <c>Succeeded</c>, so polling one with these rules never ends.
/// </summary>
public static class OperationStatus
{
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string Canceled = "Canceled";

    public static bool IsFailed(string? status) => status is Failed or Canceled;
}

/// <summary>Job Scheduler item job instance statuses (<c>…/jobs/instances/{id}</c>).</summary>
public static class JobStatus
{
    public const string Completed = "Completed";

    private static readonly HashSet<string> FailedStatuses = new(StringComparer.Ordinal) { "Failed", "Cancelled", "Canceled", "Deduped" };

    public static bool IsFailed([NotNullWhen(true)] string? status) => status is not null && FailedStatuses.Contains(status);
}
