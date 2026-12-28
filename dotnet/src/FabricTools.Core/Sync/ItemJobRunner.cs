using System.Text.Json.Nodes;
using FabricTools.Auth;
using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Display;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>Builds the poll hook that returns live spinner detail for one started job (or <c>null</c> for none).</summary>
public delegate Func<string?> JobProgressFactory(FabricClient client, Target target, ItemJobStart job);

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

    public Func<string, string?>? GetEnv { get; init; }
}

/// <summary>
/// Remote-only run / refresh (mirrors <c>run_item_job_command</c>). Targets resolve like delete; manifests are never rewritten.
/// </summary>
public static class ItemJobRunner
{
    private const string MissingTargets =
        "Provide --target / -t with workspace:artifact or workspaceId:*, or --manifest / -m with itemId entries.";

    private sealed record JobTarget(Target Target, string Name, string Workspace)
    {
        public string Where => $"{DisplayFormat.FormatItemRef(Name, Target.ItemId)} in {Workspace}";
    }

    public static int RunItemJobCommand(
        ItemJobSpec spec,
        ItemJobRequest request,
        Func<FabricClient>? makeClient = null,
        Func<PowerBiClient>? makePowerBi = null,
        CancellationToken cancel = default)
    {
        try
        {
            return Run(spec, request, makeClient ?? (() => new FabricClient()), makePowerBi ?? (() => new PowerBiClient()), cancel);
        }
        catch (SyncExitException exit)
        {
            return exit.Code;
        }
        finally
        {
            ActivityStatus.Clear();
        }
    }

    private static int Run(
        ItemJobSpec spec, ItemJobRequest req, Func<FabricClient> makeClient, Func<PowerBiClient> makePowerBi, CancellationToken cancel)
    {
        SyncCommon.EnforceReadonlyMutation($"{spec.Noun} {spec.Verb}", req.DryRun, req.GetEnv);
        if (req.TargetValues is not { Count: > 0 } && string.IsNullOrEmpty(req.Manifest))
        {
            throw SyncCommon.ExitError(MissingTargets);
        }

        try
        {
            // Reject bad selectors and a stray --filter before signing in.
            SyncCommon.CliNeedsWildcardExpand(null, req.TargetValues, CommandMode.Delete, req.NameFilter, spec.Kind);
        }
        catch (ParseException exc)
        {
            throw SyncCommon.ExitError(exc.Message);
        }

        using var client = SyncCommon.OpenClient(makeClient);
        try
        {
            List<JobTarget> targets;
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail(spec.Noun, "resolving targets")))
            {
                targets = ResolveTargets(spec, req, client);
            }

            if (req.DryRun)
            {
                foreach (var target in targets)
                {
                    Echo.Line($"[dry-run] would {spec.Verb} {spec.Label} {target.Where}", Palette.Ok);
                }

                return ExitCodes.Ok;
            }

            if (!req.Silent)
            {
                Prompts.ConfirmOrAbort(
                    string.Join('\n', targets.Select(t => $"  - {spec.Label} {t.Where}")
                        .Prepend($"About to {spec.Verb} {spec.Label}(s):")
                        .Append("Are you sure?")),
                    silent: false,
                    getEnv: req.GetEnv);
            }

            return Execute(spec, client, makePowerBi, targets, req.NoWait, cancel) ? ExitCodes.Ok : ExitCodes.Api;
        }
        catch (SyncExitException)
        {
            throw;
        }
        catch (ConfirmationAbortedException exc)
        {
            throw SyncCommon.ExitUserAbort(exc);
        }
        catch (AuthException exc)
        {
            throw SyncCommon.FailAuth(exc);
        }
        catch (Exception exc)
        {
            throw SyncCommon.ExitError(exc.Message, ExitCodes.Api);
        }
    }

    private static List<JobTarget> ResolveTargets(ItemJobSpec spec, ItemJobRequest req, FabricClient client)
    {
        ResolvedBundle bundle;
        try
        {
            bundle = SyncCommon.ResolveSyncInputs(
                CommandMode.Delete,
                spec.Kind,
                req.TargetValues,
                null,
                req.DryRun,
                null,
                req.Manifest,
                nameFilter: req.NameFilter,
                listItems: SyncCommon.ListItemsFnForKind(spec.Kind, client),
                kindLabel: SyncCommon.KindExpandLabels[spec.Kind]);
        }
        catch (Exception exc) when (exc is ParseException or ManifestException)
        {
            throw SyncCommon.ExitError(exc.Message);
        }

        return !bundle.HasTargets || bundle.Items.Count == 0
            ? throw SyncCommon.ExitError(MissingTargets)
            : [.. bundle.Items.Select(item => ResolveTarget(spec, client, item.Target))];
    }

    private static JobTarget ResolveTarget(ItemJobSpec spec, FabricClient client, Target? target)
    {
        if (target?.ItemId is null)
        {
            throw SyncCommon.ExitError($"{spec.Noun} {spec.Verb} requires concrete targets (workspaceId:itemId or workspaceId:*).");
        }

        var item = client.GetItem(target.WorkspaceId, target.ItemId);
        var expected = SyncCommon.KindExpandLabels[spec.Kind];
        if (ItemNames.Truthy(item["type"]) is { } type && type != expected)
        {
            throw SyncCommon.ExitError($"Target {target.ItemId} type is {PyRepr.Str(type)}; expected {expected}.");
        }

        return new JobTarget(
            target,
            ItemNames.Truthy(item["displayName"]) ?? ItemNames.Truthy(item["name"]) ?? target.ItemId,
            ItemNames.ResolveWorkspaceName(client, target.WorkspaceId));
    }

    /// <summary>Start each job in order (and wait unless <paramref name="noWait"/>); false when any failed.</summary>
    private static bool Execute(
        ItemJobSpec spec, FabricClient client, Func<PowerBiClient> makePowerBi, List<JobTarget> targets, bool noWait, CancellationToken cancel)
    {
        using var powerBi = spec.JobType is null ? SyncCommon.OpenClient(makePowerBi) : null;
        if (!noWait)
        {
            Panels.Info($"Waiting for each {spec.Label} {spec.Verb} to finish. Skip waiting with --no-wait / -w.");
        }

        using var interrupt = new InterruptScope(cancel);
        var ok = true;
        for (var i = 0; i < targets.Count; i++)
        {
            if (interrupt.Token.IsCancellationRequested)
            {
                throw SyncCommon.ExitWarn(Panels.AbortMessage);
            }

            var target = targets[i];
            var step = i + 1;
            string Line(string action, string? detail = null)
            {
                var text = ActivityStatus.StatusDetail(spec.Noun, action, target.Name, detail);
                return targets.Count > 1 ? ActivityStatus.ProgressMessage(step, targets.Count, text) : text;
            }

            string? jobId = null;
            var started = false;
            string? done = null;
            string? failure = null;
            try
            {
                using (ActivityStatus.Busy(Line($"starting {spec.Verb}")))
                {
                    // Not cancelled mid-request: the service may already have accepted it, and the id would be lost.
                    (jobId, var wait) = Start(spec, client, powerBi, target.Target, detail => ActivityStatus.Update(Line(spec.Progressive, detail)));
                    started = true;
                    if (!noWait)
                    {
                        ActivityStatus.Update(Line(spec.Progressive));
                        wait(interrupt.Token);
                    }
                }

                done = noWait
                    ? $"{spec.Verb} started {target.Where} · job {jobId ?? "(unknown)"}"
                    : $"{spec.Verb} completed {target.Where}";
            }
            catch (OperationCanceledException) when (started && interrupt.Token.IsCancellationRequested)
            {
                throw SyncCommon.ExitWarn(
                    $"Stopped waiting. The {spec.Label} {spec.Verb} continues in the service: "
                    + $"{DisplayFormat.FormatItemRef(target.Name, target.Target.ItemId)} · job {jobId ?? "(unknown)"}");
            }
            catch (Exception exc) when (exc is ApiException || (!started && NeverSent(exc)))
            {
                failure = $"{spec.Verb} failed {target.Where}: {exc.Message}";
            }
            catch (Exception exc) when (exc is HttpRequestException or IOException or OperationCanceledException)
            {
                // Network trouble says nothing about the job itself, so do not call it failed once it may have been accepted.
                var reason = exc is OperationCanceledException ? "The request timed out." : exc.Message;
                failure = $"{spec.Verb} status unknown {target.Where}: {reason} It may be running in the service"
                    + (started ? $" · job {jobId ?? "(unknown)"}" : ".");
            }

            if (failure is not null)
            {
                Panels.Error(failure);
                ok = false;
            }
            else
            {
                Echo.Line(done!, Palette.Ok);
            }
        }

        return ok;
    }

    /// <summary>The connection was never made, so the service cannot have accepted the job.</summary>
    private static bool NeverSent(Exception exc) => exc is HttpRequestException
    {
        HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError,
    };

    /// <summary>Start one job; returns its id and the call that waits for it.</summary>
    private static (string? JobId, Action<CancellationToken> Wait) Start(
        ItemJobSpec spec, FabricClient client, PowerBiClient? powerBi, Target target, Action<string> report)
    {
        if (powerBi is not null)
        {
            var refresh = powerBi.RefreshDataset(target.WorkspaceId, target.ItemId!);
            return (refresh.RefreshId ?? refresh.RequestId, cancel => powerBi.WaitForDatasetRefresh(refresh, cancel: cancel));
        }

        var job = client.RunOnDemandItemJob(target.WorkspaceId, target.ItemId!, spec.JobType!, spec.ExecutionData);
        return (job.JobInstanceId ?? job.Location, cancel => client.WaitForItemJob(job, ProgressHook(spec, client, target, job, report), cancel));
    }

    /// <summary>Wrap <see cref="ItemJobSpec.Progress"/> so a failed progress lookup never fails the wait.</summary>
    private static Action<JsonObject>? ProgressHook(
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
