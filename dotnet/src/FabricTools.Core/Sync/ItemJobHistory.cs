using System.Globalization;
using FabricTools.Clients;
using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools.Sync;

/// <summary>Read-only <c>status</c> (latest run per item) and <c>history</c> (recent runs per item).</summary>
public static class ItemJobHistory
{
    public const int DefaultLimit = 10;

    /// <summary>Power BI returns this many refreshes when <c>$top</c> is omitted.</summary>
    private const int PowerBiDefaultTop = 60;

    private const string NeverRun = "never run";
    private const int StatusColumn = 1;

    private static readonly string[] Headers = ["NAME", "STATUS", "TYPE", "TRIGGER", "STARTED", "DURATION", "JOB"];

    private sealed record Row(JobTarget Target, ItemJobRun? Run);

    public static int RunStatusCommand(
        ItemJobSpec spec,
        ItemJobSelection selection,
        Func<FabricClient>? makeClient = null,
        Func<PowerBiClient>? makePowerBi = null,
        Func<DateTimeOffset>? now = null) =>
        Run(spec, "status", selection, limit: 1, showTarget: true, makeClient, makePowerBi, now);

    public static int RunHistoryCommand(
        ItemJobSpec spec,
        ItemJobSelection selection,
        int limit = DefaultLimit,
        Func<FabricClient>? makeClient = null,
        Func<PowerBiClient>? makePowerBi = null,
        Func<DateTimeOffset>? now = null)
    {
        if (limit < 1)
        {
            Panels.Error("--limit / -l must be 1 or more.");
            return ExitCodes.User;
        }

        return Run(spec, "history", selection, limit, showTarget: false, makeClient, makePowerBi, now);
    }

    private static int Run(
        ItemJobSpec spec,
        string command,
        ItemJobSelection selection,
        int limit,
        bool showTarget,
        Func<FabricClient>? makeClient,
        Func<PowerBiClient>? makePowerBi,
        Func<DateTimeOffset>? now) =>
        ItemJobTargets.Run(spec, command, selection, makeClient, (client, targets) =>
        {
            using var powerBi = spec.JobType is null ? SyncCommon.OpenClient(makePowerBi ?? (() => new PowerBiClient())) : null;
            var rows = new List<Row>();
            var failures = new List<string>();
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                var line = ActivityStatus.StatusDetail(spec.Noun, $"loading {spec.Verb} {command}", target.Name);
                try
                {
                    using (ActivityStatus.Busy(targets.Count > 1 ? ActivityStatus.ProgressMessage(i + 1, targets.Count, line) : line))
                    {
                        var runs = ListRuns(client, powerBi, target, limit);
                        rows.AddRange(runs.Count == 0 ? [new Row(target, null)] : runs.Take(limit).Select(run => new Row(target, run)));
                    }
                }
                catch (Exception exc) when (exc is ApiException or HttpRequestException or IOException or OperationCanceledException)
                {
                    failures.Add($"{command} failed {target.Where}: {(exc is OperationCanceledException ? "The request timed out." : exc.Message)}");
                }
            }

            if (rows.Count > 0)
            {
                Print(rows, showTarget, (now ?? (() => DateTimeOffset.UtcNow))());
            }

            failures.ForEach(Panels.Error);
            return failures.Count == 0 ? ExitCodes.Ok : ExitCodes.Api;
        });

    /// <summary>Runs of one item, newest first (Power BI for semantic models, Job Scheduler for the rest).</summary>
    internal static List<ItemJobRun> ListRuns(FabricClient client, PowerBiClient? powerBi, JobTarget target, int limit = DefaultLimit)
    {
        var (workspaceId, itemId) = (target.Target.WorkspaceId, target.Target.ItemId!);
        return ItemJobRun.NewestFirst(powerBi is null
            ? client.ListItemJobInstances(workspaceId, itemId).Select(ItemJobRun.FromJobInstance)
            : powerBi.ListDatasetRefreshes(workspaceId, itemId, limit > PowerBiDefaultTop ? limit : null).Select(ItemJobRun.FromDatasetRefresh));
    }

    private static void Print(List<Row> rows, bool showTarget, DateTimeOffset now)
    {
        var showError = rows.Any(row => row.Run?.Error is not null);
        List<string> headers = [.. Headers];
        if (showTarget)
        {
            headers.Add("TARGET");
        }

        if (showError)
        {
            headers.Add("ERROR");
        }

        Tables.Print(headers, [.. rows.Select(row => Cells(row, showTarget, showError, now))], CellStyle);
    }

    private static Style? CellStyle(string[] row, int column) =>
        column == StatusColumn ? Palette.JobStatusStyle(row[column]) : Tables.DefaultStyle(row, column);

    private static string[] Cells(Row row, bool showTarget, bool showError, DateTimeOffset now)
    {
        var run = row.Run;
        List<string> cells =
        [
            row.Target.Name,
            run?.Status ?? NeverRun,
            run?.Type ?? "-",
            run?.Trigger ?? "-",
            run?.Start?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "-",
            Duration(run, now),
            run?.Id ?? "-",
        ];
        if (showTarget)
        {
            cells.Add($"{row.Target.Target.WorkspaceId}:{row.Target.Target.ItemId}");
        }

        if (showError)
        {
            // Service messages may span lines; a row must not.
            cells.Add(run?.Error is { } error ? string.Join(' ', error.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : "-");
        }

        return [.. cells];
    }

    /// <summary><c>h:mm:ss</c>, counted up to now while the run is active; <c>-</c> when the service gives no end for a finished run.</summary>
    private static string Duration(ItemJobRun? run, DateTimeOffset now)
    {
        if (run?.Start is not { } start || (run.End ?? (run.Status == "InProgress" ? now : null)) is not { } end || end < start)
        {
            return "-";
        }

        var span = end - start;
        return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}");
    }
}
