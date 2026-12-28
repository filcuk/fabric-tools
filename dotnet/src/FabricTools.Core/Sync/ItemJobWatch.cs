using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Platform;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary><c>watch</c>: wait for runs that are already going, whoever started them. Never starts one.</summary>
public static class ItemJobWatch
{
    /// <summary>
    /// Follow every active run of each target, or only <paramref name="jobId"/> (which may have finished already) of a single one.
    /// </summary>
    public static int RunWatchCommand(
        ItemJobSpec spec,
        ItemJobSelection selection,
        string? jobId = null,
        bool notify = false,
        Func<FabricClient>? makeClient = null,
        Func<PowerBiClient>? makePowerBi = null,
        IDesktopNotifier? notifier = null,
        CancellationToken cancel = default)
    {
        jobId = jobId?.Trim();
        if (jobId is not null && !DisplayFormat.IsGuid(jobId))
        {
            Panels.Error("--job / -j must be a job id (GUID), as shown by history or --no-wait.");
            return ExitCodes.User;
        }

        return ItemJobTargets.Run(spec, "watch", selection, makeClient, (client, targets) =>
        {
            if (jobId is not null && targets.Count != 1)
            {
                throw SyncCommon.ExitError($"--job / -j needs exactly one target; got {targets.Count}.");
            }

            using var powerBi = spec.JobType is null ? SyncCommon.OpenClient(makePowerBi ?? (() => new PowerBiClient())) : null;
            var ok = true;
            List<JobStep> steps;
            if (jobId is not null)
            {
                using (ActivityStatus.Busy(ActivityStatus.StatusDetail(spec.Noun, $"finding {spec.Verb}", targets[0].Name)))
                {
                    steps = [FindRun(spec, client, powerBi, targets[0], jobId)];
                }
            }
            else
            {
                (steps, ok) = FindActive(spec, client, powerBi, targets);
                if (steps.Count == 0)
                {
                    if (ok)
                    {
                        Panels.Warn(targets.Count == 1
                            ? $"No {spec.Verb} in progress for {targets[0].Where}."
                            : $"No {spec.Verb} in progress for any of the {targets.Count} targets.");
                    }

                    return ok ? ExitCodes.Ok : ExitCodes.Api;
                }
            }

            return ItemJobRunner.RunSteps(spec, steps, noWait: false, notify ? notifier ?? DesktopNotifier.Default : null, cancel) && ok ? ExitCodes.Ok : ExitCodes.Api;
        });
    }

    private static (List<JobStep> Steps, bool Ok) FindActive(
        ItemJobSpec spec, FabricClient client, PowerBiClient? powerBi, List<JobTarget> targets)
    {
        var steps = new List<JobStep>();
        var failures = new List<string>();
        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            var line = ActivityStatus.StatusDetail(spec.Noun, $"finding active {spec.Verb}", target.Name);
            try
            {
                using (ActivityStatus.Busy(targets.Count > 1 ? ActivityStatus.ProgressMessage(i + 1, targets.Count, line) : line))
                {
                    steps.AddRange(ItemJobHistory.ListRuns(client, powerBi, target)
                        .Where(run => run.IsActive && run.Id is not null)
                        .Select(run => Attach(spec, client, powerBi, target, run)));
                }
            }
            catch (Exception exc) when (exc is ApiException or HttpRequestException or IOException or OperationCanceledException)
            {
                failures.Add($"watch failed {target.Where}: {(exc is OperationCanceledException ? "The request timed out." : exc.Message)}");
            }
        }

        failures.ForEach(Panels.Error);
        return (steps, failures.Count == 0);
    }

    private static JobStep FindRun(ItemJobSpec spec, FabricClient client, PowerBiClient? powerBi, JobTarget target, string jobId)
    {
        var (workspaceId, itemId) = (target.Target.WorkspaceId, target.Target.ItemId!);
        if (powerBi is not null)
        {
            return powerBi.FindDatasetRefresh(workspaceId, itemId, jobId) is not { } entry
                ? throw NotFound()
                : ItemJobRun.FromDatasetRefresh(entry) is { IsActive: true } active
                    ? Attach(spec, client, powerBi, target, active)
                    : new JobStep(target, _ => (entry.Text("requestId"), _ => PowerBiClient.CheckFinishedRefresh(entry)), Attached: true);
        }

        try
        {
            return Attach(spec, client, null, target, ItemJobRun.FromJobInstance(client.GetItemJobInstance(workspaceId, itemId, jobId)) with { Id = jobId });
        }
        catch (FabricApiException exc) when (exc.StatusCode == 404)
        {
            throw NotFound();
        }

        SyncExitException NotFound() => SyncCommon.ExitError($"No {spec.Verb} {jobId} found for {target.Where}.");
    }

    /// <summary>Wait on a listed run. A Fabric run that has ended reports its result on the first poll.</summary>
    private static JobStep Attach(ItemJobSpec spec, FabricClient client, PowerBiClient? powerBi, JobTarget target, ItemJobRun run)
    {
        var (workspaceId, itemId) = (target.Target.WorkspaceId, target.Target.ItemId!);
        if (powerBi is not null)
        {
            var refresh = new DatasetRefreshStart(workspaceId, itemId, run.Id, null, null);
            return new JobStep(target, _ => (run.Id, cancel => powerBi.WaitForDatasetRefresh(refresh, cancel: cancel)), Attached: true);
        }

        var job = new ItemJobStart(workspaceId, itemId, run.Type ?? spec.JobType!, run.Id, null, RetryAfter: 0, StartedAt: run.Start);
        return new JobStep(
            target,
            report => (run.Id, cancel => client.WaitForItemJob(job, ItemJobRunner.ProgressHook(spec, client, target.Target, job, report), cancel)),
            Attached: true);
    }
}
