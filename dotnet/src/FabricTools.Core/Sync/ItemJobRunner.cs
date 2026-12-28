using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Platform;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>Builds the poll hook that returns live spinner detail for one started job (or <c>null</c> for none).</summary>
public delegate Func<string?> JobProgressFactory(FabricClient client, Target target, ItemJobStart job);

/// <summary>
/// Builds <c>executionData.parameters</c> for one target from <c>--parameter</c> values; throws <see cref="ParseException"/>
/// when a value does not fit.
/// </summary>
public delegate JsonObject JobParametersBuilder(FabricClient client, Target target, IReadOnlyList<JobParameter> parameters);

/// <summary>How one kind runs or refreshes remotely (mirrors <c>sync/item_job.ItemJobSpec</c>).</summary>
public sealed record ItemJobSpec
{
    public required string Kind { get; init; }

    /// <summary>Command group, used in spinner lines.</summary>
    public required string Noun { get; init; }

    /// <summary>Item noun in prose.</summary>
    public required string Label { get; init; }

    /// <summary><c>run</c> or <c>refresh</c>.</summary>
    public required string Verb { get; init; }

    public required string Progressive { get; init; }

    /// <summary>Fabric Job Scheduler type; <c>null</c> refreshes a dataset through Power BI.</summary>
    public string? JobType { get; init; }

    public JsonObject? ExecutionData { get; init; }

    public JobProgressFactory? Progress { get; init; }

    /// <summary><c>null</c> when the job takes no parameters (no <c>--parameter</c> option).</summary>
    public JobParametersBuilder? Parameters { get; init; }
}

/// <summary>One run / refresh invocation.</summary>
public sealed class ItemJobRequest
{
    public IReadOnlyList<string>? TargetValues { get; init; }

    public string? Manifest { get; init; }

    public string? NameFilter { get; init; }

    public bool Silent { get; init; }

    public bool DryRun { get; init; }

    public bool NoWait { get; init; }

    /// <summary>Desktop notification once every job has ended.</summary>
    public bool Notify { get; init; }

    /// <summary>Raw <c>--parameter</c> values (<c>name[:type]=value</c>).</summary>
    public IReadOnlyList<string>? Parameters { get; init; }

    public Func<string, string?>? GetEnv { get; init; }
}

/// <summary>
/// One job to follow. <see cref="Begin"/> starts it, or for an <see cref="Attached"/> one (<c>watch</c>) only names the run; it
/// gets the spinner-detail callback and returns the job id and the call that waits.
/// </summary>
internal sealed record JobStep(JobTarget Target, Func<Action<string>, (string? JobId, Action<CancellationToken> Wait)> Begin, bool Attached = false);

/// <summary>
/// Remote-only run / refresh (mirrors <c>run_item_job_command</c>). Targets resolve like delete; manifests are never rewritten.
/// </summary>
public static class ItemJobRunner
{
    public static int RunItemJobCommand(
        ItemJobSpec spec,
        ItemJobRequest request,
        Func<FabricClient>? makeClient = null,
        Func<PowerBiClient>? makePowerBi = null,
        IDesktopNotifier? notifier = null,
        CancellationToken cancel = default)
    {
        if (request.Notify && request.NoWait)
        {
            Panels.Error("--notify needs to wait for the result; remove --no-wait / -w.");
            return ExitCodes.User;
        }

        notifier = request.Notify ? notifier ?? DesktopNotifier.Default : null;
        List<JobParameter> parameters;
        try
        {
            SyncCommon.EnforceReadonlyMutation($"{spec.Noun} {spec.Verb}", request.DryRun, request.GetEnv);
            parameters = ParseParameters(spec, request.Parameters);
        }
        catch (SyncExitException exit)
        {
            return exit.Code;
        }

        return ItemJobTargets.Run(
            spec,
            spec.Verb,
            new ItemJobSelection(request.TargetValues, request.Manifest, request.NameFilter),
            makeClient,
            (client, targets) => Run(spec, request, parameters, client, targets, makePowerBi ?? (() => new PowerBiClient()), notifier, cancel));
    }

    /// <summary>Reject bad <c>--parameter</c> values before signing in.</summary>
    private static List<JobParameter> ParseParameters(ItemJobSpec spec, IReadOnlyList<string>? values)
    {
        if (values is not { Count: > 0 })
        {
            return [];
        }

        if (spec.Parameters is null)
        {
            throw SyncCommon.ExitError($"{spec.Noun} {spec.Verb} does not take --parameter.");
        }

        try
        {
            return ItemJobParameters.Parse(values);
        }
        catch (ParseException exc)
        {
            throw SyncCommon.ExitError(exc.Message);
        }
    }

    private static int Run(
        ItemJobSpec spec,
        ItemJobRequest req,
        List<JobParameter> parameters,
        FabricClient client,
        List<JobTarget> targets,
        Func<PowerBiClient> makePowerBi,
        IDesktopNotifier? notifier,
        CancellationToken cancel)
    {
        // Entry parameters (from -m) with -p on top; built before dry-run and confirm, so a value that does not fit fails
        // before anything starts.
        var perTarget = targets.Select(t => ItemJobParameters.Merge(t.Parameters ?? [], parameters)).ToList();
        var executionData = targets.Select((t, i) => ExecutionDataFor(spec, client, t, perTarget[i])).ToList();
        string Suffix(int i) => perTarget[i].Count > 0 ? $" · parameters: {ItemJobParameters.Display(perTarget[i])}" : string.Empty;
        if (req.DryRun)
        {
            for (var i = 0; i < targets.Count; i++)
            {
                Echo.Line($"[dry-run] would {spec.Verb} {spec.Label} {targets[i].Where}{Suffix(i)}", Palette.Ok);
            }

            return ExitCodes.Ok;
        }

        if (!req.Silent)
        {
            Prompts.ConfirmOrAbort(
                string.Join('\n', targets.Select((t, i) => $"  - {spec.Label} {t.Where}{Suffix(i)}")
                    .Prepend($"About to {spec.Verb} {spec.Label}(s):")
                    .Append("Are you sure?")),
                silent: false,
                getEnv: req.GetEnv);
        }

        return Execute(spec, client, makePowerBi, targets, executionData, req.NoWait, notifier, cancel) ? ExitCodes.Ok : ExitCodes.Api;
    }

    /// <summary>The spec's fixed <c>executionData</c> plus <c>parameters</c> for <paramref name="target"/>.</summary>
    private static JsonObject? ExecutionDataFor(ItemJobSpec spec, FabricClient client, JobTarget target, List<JobParameter> parameters)
    {
        if (parameters.Count == 0 || spec.Parameters is null)
        {
            return spec.ExecutionData;
        }

        JsonObject built;
        try
        {
            built = spec.Parameters(client, target.Target, parameters);
        }
        catch (ParseException exc)
        {
            throw SyncCommon.ExitError($"{spec.Label} {target.Where}: {exc.Message}");
        }

        var data = spec.ExecutionData?.DeepClone().AsObject() ?? [];
        data["parameters"] = built;
        return data;
    }

    /// <summary>Start each job in order (and wait unless <paramref name="noWait"/>); false when any failed.</summary>
    private static bool Execute(
        ItemJobSpec spec,
        FabricClient client,
        Func<PowerBiClient> makePowerBi,
        List<JobTarget> targets,
        List<JsonObject?> executionData,
        bool noWait,
        IDesktopNotifier? notifier,
        CancellationToken cancel)
    {
        using var powerBi = spec.JobType is null ? SyncCommon.OpenClient(makePowerBi) : null;
        if (!noWait)
        {
            Panels.Info($"Waiting for each {spec.Label} {spec.Verb} to finish. Skip waiting with --no-wait / -w.");
        }

        return RunSteps(
            spec,
            [.. targets.Select((target, i) => new JobStep(target, report => Start(spec, client, powerBi, target.Target, executionData[i], report)))],
            noWait,
            notifier,
            cancel);
    }

    /// <summary>
    /// Begin and (unless <paramref name="noWait"/>) wait for each step in order, then tell <paramref name="notifier"/>; false
    /// when any failed.
    /// </summary>
    internal static bool RunSteps(ItemJobSpec spec, IReadOnlyList<JobStep> steps, bool noWait, IDesktopNotifier? notifier, CancellationToken cancel)
    {
        var results = new List<(JobTarget Target, JobOutcome Outcome)>();
        var startedIds = new List<(JobTarget Target, string? JobId)>();
        using var interrupt = new InterruptScope(cancel);
        var ok = true;
        for (var i = 0; i < steps.Count; i++)
        {
            if (interrupt.Token.IsCancellationRequested)
            {
                throw SyncCommon.ExitWarn(Panels.AbortMessage);
            }

            var step = steps[i];
            var target = step.Target;
            var number = i + 1;
            string Line(string action, string? detail = null)
            {
                var text = ActivityStatus.StatusDetail(spec.Noun, action, target.Name, detail);
                return steps.Count > 1 ? ActivityStatus.ProgressMessage(number, steps.Count, text) : text;
            }

            string? jobId = null;

            // One item can have several watched runs, so tell them apart.
            string RunSuffix() => step.Attached ? $" · job {jobId}" : string.Empty;
            var started = false;
            string? done = null;
            string? failure = null;
            var outcome = JobOutcome.Completed;
            try
            {
                using (ActivityStatus.Busy(Line(step.Attached ? spec.Progressive : $"starting {spec.Verb}")))
                {
                    // Not cancelled mid-request: the service may already have accepted it, and the id would be lost.
                    (jobId, var wait) = step.Begin(detail => ActivityStatus.Update(Line(spec.Progressive, detail)));
                    started = true;
                    if (!noWait)
                    {
                        ActivityStatus.Update(Line(spec.Progressive));
                        wait(interrupt.Token);
                    }
                }

                done = noWait
                    ? $"{spec.Verb} started {target.Where} · job {jobId ?? "(unknown)"}"
                    : $"{spec.Verb} completed {target.Where}{RunSuffix()}";
            }
            catch (OperationCanceledException) when (started && interrupt.Token.IsCancellationRequested)
            {
                throw SyncCommon.ExitWarn(
                    $"Stopped waiting. The {spec.Label} {spec.Verb} continues in the service: "
                    + $"{DisplayFormat.FormatItemRef(target.Name, target.Target.ItemId)} · job {jobId ?? "(unknown)"}");
            }
            catch (Exception exc) when (exc is ApiException || (!started && NeverSent(exc)))
            {
                failure = $"{spec.Verb} failed {target.Where}{RunSuffix()}: {exc.Message}";
                outcome = JobOutcome.Failed;
            }
            catch (Exception exc) when (exc is HttpRequestException or IOException or OperationCanceledException)
            {
                // Network trouble says nothing about the job itself, so do not call it failed once it may have been accepted.
                var reason = exc is OperationCanceledException ? "The request timed out." : exc.Message;
                failure = $"{spec.Verb} status unknown {target.Where}: {reason} It may be running in the service"
                    + (started ? $" · job {jobId ?? "(unknown)"}" : ".");
                outcome = JobOutcome.Unknown;
            }
            catch (Exception exc) when (notifier is not null && exc is not SyncExitException)
            {
                // Such as an expired sign-in: this ends the command, and whoever asked to be told is likely away.
                ActivityStatus.Clear();
                ItemJobNotice.Send(notifier, spec, [.. results, (target, JobOutcome.Unknown)], interrupt.Token);
                throw;
            }

            results.Add((target, outcome));
            if (failure is not null)
            {
                Panels.Error(failure);
                ok = false;
            }
            else
            {
                Echo.Line(done!, Palette.Ok);
                startedIds.Add((target, jobId));
            }
        }

        if (noWait)
        {
            PrintWatchHint(spec, startedIds);
        }

        if (notifier is not null)
        {
            ItemJobNotice.Send(notifier, spec, results, interrupt.Token);
        }

        return ok;
    }

    /// <summary>How to follow jobs left running; on stderr and unwrapped, so the command can be copied.</summary>
    private static void PrintWatchHint(ItemJobSpec spec, List<(JobTarget Target, string? JobId)> started)
    {
        if (started is [var (target, jobId)] && jobId is not null && DisplayFormat.IsGuid(jobId))
        {
            Echo.Line(
                $"Follow it with: fabric-tools {spec.Noun} watch -t {target.Target.WorkspaceId}:{target.Target.ItemId} -j {jobId}", Palette.Dim, err: true);
        }
        else if (started.Count > 1)
        {
            Echo.Line($"Follow them with fabric-tools {spec.Noun} watch and the same targets.", Palette.Dim, err: true);
        }
    }

    /// <summary>The connection was never made, so the service cannot have accepted the job.</summary>
    private static bool NeverSent(Exception exc) => exc is HttpRequestException
    {
        HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError,
    };

    /// <summary>Start one job; returns its id and the call that waits for it.</summary>
    private static (string? JobId, Action<CancellationToken> Wait) Start(
        ItemJobSpec spec, FabricClient client, PowerBiClient? powerBi, Target target, JsonObject? executionData, Action<string> report)
    {
        if (powerBi is not null)
        {
            var refresh = powerBi.RefreshDataset(target.WorkspaceId, target.ItemId!);
            return (refresh.RefreshId ?? refresh.RequestId, cancel => powerBi.WaitForDatasetRefresh(refresh, cancel: cancel));
        }

        var job = client.RunOnDemandItemJob(target.WorkspaceId, target.ItemId!, spec.JobType!, executionData);
        return (job.JobInstanceId ?? job.Location, cancel => client.WaitForItemJob(job, ProgressHook(spec, client, target, job, report), cancel));
    }

    /// <summary>Wrap <see cref="ItemJobSpec.Progress"/> so a failed progress lookup never fails the wait.</summary>
    internal static Action<JsonObject>? ProgressHook(
        ItemJobSpec spec, FabricClient client, Target target, ItemJobStart job, Action<string> report)
    {
        if (spec.Progress is null)
        {
            return null;
        }

        Func<string?> detailFor;
        try
        {
            detailFor = spec.Progress(client, target, job);
        }
        catch (Exception)
        {
            return null;
        }

        return _ =>
        {
            string? detail;
            try
            {
                detail = detailFor();
            }
            catch (Exception)
            {
                return;
            }

            if (!string.IsNullOrEmpty(detail))
            {
                report(detail);
            }
        };
    }
}
