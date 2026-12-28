using System.Text.Json.Nodes;
using FabricTools.Auth;
using FabricTools.Clients;
using FabricTools.Definitions;
using FabricTools.Display;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>One sync invocation (CLI / interactive / pack); runtime fields are filled by the orchestrator.</summary>
public sealed class SyncRequest
{
    public required CommandMode Mode { get; init; }

    public IReadOnlyList<string>? TargetValues { get; init; }

    public bool Silent { get; init; }

    public bool DryRun { get; init; }

    public string? NameFilter { get; init; }

    public IReadOnlyList<string>? OriginValues { get; init; }

    public IReadOnlyList<string?>? Names { get; init; }

    public string? Manifest { get; init; }

    public Action<SyncSuccess>? OnSuccess { get; init; }

    public IReadOnlyList<string>? RemapValues { get; init; }

    /// <summary>Pack orchestration's per-target maps (wins over <see cref="RemapValues"/> and manifest refs).</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>?>? GuidMapsOverride { get; init; }

    /// <summary>One kind's entries of a loaded pack (pack orchestration); replaces targets, origins and <see cref="Manifest"/>.</summary>
    public DeploymentManifest? PackEntries { get; init; }

    /// <summary>File the <see cref="PackEntries"/> came from, for messages.</summary>
    public string? PackPath { get; init; }

    /// <summary>Environment lookup for read-only and confirm notes (tests inject one).</summary>
    public Func<string, string?>? GetEnv { get; init; }

    // Runtime (filled by the orchestrator).
    public List<WorkItem> Items { get; set; } = [];

    public IReadOnlyList<string?>? ResolvedNames { get; set; }

    public bool HasTargets { get; set; }

    public bool HasFiles { get; set; }

    public bool HasOrigins { get; set; }

    public List<string>? DisplayNames { get; set; }

    public List<IReadOnlyDictionary<string, string>?>? GuidMaps { get; set; }

    public string? MapLine { get; set; }

    /// <summary>Kind-specific state from <see cref="KindSpec{TClient}.AfterResolve"/> (cell indices, report join, …).</summary>
    public Dictionary<string, object?> Extras { get; } = new(StringComparer.Ordinal);
}

/// <summary>Resolve inputs for <paramref name="request"/>; <paramref name="listItems"/> is set when wildcards need expanding.</summary>
public delegate ResolvedBundle ResolveInputsFn(SyncRequest request, Func<string, IEnumerable<JsonObject>>? listItems, string? kindLabel);

/// <summary>Per-kind hooks for the shared sync loop (mirrors <c>sync/orchestrator.KindSpec</c>).</summary>
public sealed class KindSpec<TClient>
    where TClient : class, IServiceClient
{
    public required string Kind { get; init; }

    public required string StatusLabel { get; init; }

    public required Func<TClient> MakeClient { get; init; }

    public required ResolveInputsFn ResolveInputs { get; init; }

    public required Func<IReadOnlyList<WorkItem>, IReadOnlyList<string?>?, List<string>> ResolveDeployNames { get; init; }

    public required Func<TClient?, SyncRequest, List<CheckResult>> RunDryRun { get; init; }

    public required Func<TClient, IReadOnlyList<WorkItem>, List<WorkItem>> ResolveDownloadFiles { get; init; }

    public required Action<TClient, SyncRequest> ConfirmDownload { get; init; }

    public required Action<TClient, SyncRequest> ConfirmDeploy { get; init; }

    public required Action<TClient, SyncRequest> ConfirmDelete { get; init; }

    public required Func<TClient, SyncRequest, List<OpResult>> RunDownload { get; init; }

    public required Func<TClient, SyncRequest, List<OpResult>> RunDeploy { get; init; }

    public required Func<TClient, SyncRequest, List<CompareResult>> RunCompare { get; init; }

    public required Func<TClient, SyncRequest, List<OpResult>> RunDelete { get; init; }

    public bool SupportsRemap { get; init; }

    /// <summary>Exceptions during resolve that become a user Error panel (Python <c>parse_exceptions</c>).</summary>
    public Func<Exception, bool> IsParseException { get; init; } = exc => exc is ParseException or ManifestException;

    public Action<SyncRequest>? ValidateFlags { get; init; }

    public Action<SyncRequest>? AfterResolve { get; init; }

    public Action<SyncRequest>? DryRunNotes { get; init; }

    public Action<SyncRequest, TClient>? PrepareDeploy { get; init; }

    /// <summary>Report <c>semanticModelId</c> values for the manifest rewrite.</summary>
    public Func<SyncRequest, IReadOnlyList<string?>?>? ManifestSemanticModelIds { get; init; }

    public Action<OpResult>? EchoCreated { get; init; }
}

/// <summary>Shared download / deploy / compare / delete (or dry-run) loop (mirrors <c>run_sync_command</c>).</summary>
public static class SyncOrchestrator
{
    /// <summary>Download destinations written as one file; every other kind writes a folder.</summary>
    private static readonly HashSet<string> SingleFileExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".ipynb", ".json", ".pbix", ".rdl" };

    /// <summary>Run one sync command and return its exit code.</summary>
    public static int RunSyncCommand<TClient>(KindSpec<TClient> spec, SyncRequest req)
        where TClient : class, IServiceClient
    {
        try
        {
            Run(spec, req);
            return ExitCodes.Ok;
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

    private static void Run<TClient>(KindSpec<TClient> spec, SyncRequest req)
        where TClient : class, IServiceClient
    {
        SyncCommon.EnforceReadonlyCommand(req.Mode, req.DryRun, req.GetEnv);
        spec.ValidateFlags?.Invoke(req);

        TClient? expandClient;
        try
        {
            expandClient = ResolveWithExpand(spec, req);
            spec.AfterResolve?.Invoke(req);
        }
        catch (Exception exc) when (exc is not SyncExitException && spec.IsParseException(exc))
        {
            throw SyncCommon.ExitError(exc.Message);
        }

        SetupGuidMaps(spec, req);

        if (req.DryRun)
        {
            RunDryRun(spec, req, expandClient);
            return;
        }

        ResolveDisplayNames(spec, req);

        var client = expandClient ?? SyncCommon.OpenClient(spec.MakeClient);
        try
        {
            switch (req.Mode)
            {
                case CommandMode.Download:
                    RunDownload(spec, req, client);
                    break;
                case CommandMode.Deploy:
                    RunDeploy(spec, req, client);
                    break;
                case CommandMode.Compare:
                    RunCompare(spec, req, client);
                    break;
                case CommandMode.Delete:
                    RunDelete(spec, req, client);
                    break;
                default:
                    throw SyncCommon.ExitError($"Unknown mode: {req.Mode}");
            }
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
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>Resolve work items; returns the client opened for wildcard expansion, if any.</summary>
    private static TClient? ResolveWithExpand<TClient>(KindSpec<TClient> spec, SyncRequest req)
        where TClient : class, IServiceClient
    {
        TClient? expandClient = null;
        ResolvedBundle bundle;
        if (SyncCommon.CliNeedsWildcardExpand(req.OriginValues, req.TargetValues, req.Mode, req.NameFilter, spec.Kind))
        {
            expandClient = SyncCommon.OpenClient(spec.MakeClient);
            var listItems = SyncCommon.ListItemsFnForKind(spec.Kind, expandClient);
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail(spec.StatusLabel, "expanding selectors")))
            {
                bundle = spec.ResolveInputs(req, listItems, SyncCommon.KindExpandLabels[spec.Kind]);
            }
        }
        else
        {
            bundle = spec.ResolveInputs(req, null, null);
        }

        req.Items = bundle.Items;
        req.ResolvedNames = bundle.ResolvedNames;
        req.HasTargets = bundle.HasTargets;
        req.HasFiles = bundle.HasFiles;
        req.HasOrigins = bundle.HasOrigins;
        return expandClient;
    }

    private static void SetupGuidMaps<TClient>(KindSpec<TClient> spec, SyncRequest req)
        where TClient : class, IServiceClient
    {
        if (!spec.SupportsRemap || req.Mode != CommandMode.Deploy)
        {
            req.GuidMaps = null;
            req.MapLine = null;
            return;
        }

        if (req.GuidMapsOverride is not null)
        {
            req.GuidMaps = [.. req.GuidMapsOverride];
            req.MapLine = req.GuidMapsOverride.Any(m => m is { Count: > 0 })
                ? "Will apply GUID remap map(s) from pack orchestration."
                : null;
            return;
        }

        var specs = SyncCommon.ResolveDeployGuidMaps(req.RemapValues, req.Items.Count, req.HasTargets, req.Manifest, spec.Kind);
        req.GuidMaps = [.. specs.Select(s => s?.Mapping)];
        req.MapLine = specs.Count > 0 ? GuidMap.ConfirmLine(specs) : null;
    }

    private static void ResolveDisplayNames<TClient>(KindSpec<TClient> spec, SyncRequest req)
        where TClient : class, IServiceClient
    {
        if (req.Mode != CommandMode.Deploy)
        {
            req.DisplayNames = null;
            return;
        }

        try
        {
            req.DisplayNames = spec.ResolveDeployNames(req.Items, req.ResolvedNames);
        }
        catch (ParseException exc)
        {
            throw SyncCommon.ExitError(exc.Message);
        }
    }

    private static void WriteManifest<TClient>(
        KindSpec<TClient> spec,
        SyncRequest req,
        IReadOnlyList<OpResult>? opResults = null,
        IReadOnlyList<CompareResult>? compareResults = null,
        IReadOnlyList<string>? displayNames = null)
        where TClient : class, IServiceClient =>
        SyncCommon.WriteManifestAfterSuccess(
            req.Manifest,
            req.Items,
            displayNames,
            opResults,
            compareResults,
            spec.Kind,
            spec.ManifestSemanticModelIds?.Invoke(req));

    private static void RunDryRun<TClient>(KindSpec<TClient> spec, SyncRequest req, TClient? expandClient)
        where TClient : class, IServiceClient
    {
        var client = expandClient;
        List<CheckResult> results;
        try
        {
            if ((req.HasTargets || req.HasOrigins) && client is null)
            {
                client = SyncCommon.OpenClient(spec.MakeClient);
            }

            using (ActivityStatus.Busy(ActivityStatus.StatusDetail(spec.StatusLabel, "checking")))
            {
                results = spec.RunDryRun(client, req);

                // A failed remote has no name to build a default path from (the lookup would fall back to the item id).
                if (req.Mode == CommandMode.Download && (results.All(r => r.Ok) || req.Items.All(i => i.File is not null && !LocalPaths.IsFolder(i.File))))
                {
                    results = [.. CheckDownloadPaths(spec, req, client!), .. results];
                }
            }
        }
        catch (SyncExitException)
        {
            throw;
        }
        catch (AuthException exc)
        {
            throw SyncCommon.FailAuth(exc);
        }
        catch (ParseException exc)
        {
            throw SyncCommon.ExitError(exc.Message);
        }
        catch (Exception exc)
        {
            throw SyncCommon.ExitError($"dry-run failed: {exc.Message}", ExitCodes.Api);
        }
        finally
        {
            client?.Dispose();
        }

        var failed = false;
        foreach (var result in results)
        {
            if (result.Ok)
            {
                Echo.Line(result.Message, Palette.Ok);
            }
            else
            {
                Panels.Error(result.Message);
                failed = true;
            }
        }

        if (!failed)
        {
            spec.DryRunNotes?.Invoke(req);
        }

        // Every download item has a path by now, given or default.
        if (!failed && req.HasTargets && (req.HasFiles || req.HasOrigins || req.Mode == CommandMode.Download))
        {
            ResolveDisplayNames(spec, req);
            WriteManifest(spec, req, displayNames: req.DisplayNames);
            SyncCommon.NotifySuccess(req.OnSuccess, req.Items, req.DisplayNames);
        }

        throw new SyncExitException(failed ? ExitCodes.User : ExitCodes.Ok);
    }

    /// <summary>
    /// Dry-run lines for download paths, given or default. They are destinations, so they need not exist or hold a
    /// valid definition; only a file where a folder is needed (or the reverse) fails.
    /// </summary>
    private static List<CheckResult> CheckDownloadPaths<TClient>(KindSpec<TClient> spec, SyncRequest req, TClient client)
        where TClient : class, IServiceClient
    {
        req.Items = spec.ResolveDownloadFiles(client, req.Items);
        var results = new List<CheckResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in req.Items.Select(i => i.File).OfType<string>().Where(f => seen.Add(Path.GetFullPath(f))))
        {
            var label = DisplayFormat.FormatLocalPath(file);
            var writesFile = SingleFileExtensions.Contains(Path.GetExtension(file));
            var wrongType = writesFile ? Directory.Exists(file) : File.Exists(file);
            results.Add(wrongType
                ? new CheckResult(false, $"local fail: {label} — {(writesFile ? "a folder" : "a file")} with this name already exists")
                : new CheckResult(true, $"local ok: {label} ({(ConfirmText.PathExists(file) ? "will be overwritten" : "will be created")})"));
        }

        return results;
    }

    private static void RunDownload<TClient>(KindSpec<TClient> spec, SyncRequest req, TClient client)
        where TClient : class, IServiceClient
    {
        req.Items = spec.ResolveDownloadFiles(client, req.Items);
        spec.ConfirmDownload(client, req);

        // Start on `checking` so kinds that preflight (e.g. report join) never flash a premature `downloading`.
        List<OpResult> results;
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail(spec.StatusLabel, "checking")))
        {
            results = spec.RunDownload(client, req);
        }

        SyncCommon.PrintOpResults(results);
        WriteManifest(spec, req, opResults: results);
        SyncCommon.NotifySuccess(req.OnSuccess, req.Items, null, results);
        throw SyncCommon.ExitFromOpResults(results);
    }

    private static void RunDeploy<TClient>(KindSpec<TClient> spec, SyncRequest req, TClient client)
        where TClient : class, IServiceClient
    {
        spec.PrepareDeploy?.Invoke(req, client);
        spec.ConfirmDeploy(client, req);
        List<OpResult> results;
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail(spec.StatusLabel, "deploying")))
        {
            results = spec.RunDeploy(client, req);
        }

        SyncCommon.PrintOpResults(results);
        var echo = spec.EchoCreated ?? DefaultEchoCreated;
        foreach (var result in results)
        {
            echo(result);
        }

        WriteManifest(spec, req, opResults: results, displayNames: req.DisplayNames);
        SyncCommon.NotifySuccess(req.OnSuccess, req.Items, req.DisplayNames, results);
        throw SyncCommon.ExitFromOpResults(results);
    }

    private static void RunCompare<TClient>(KindSpec<TClient> spec, SyncRequest req, TClient client)
        where TClient : class, IServiceClient
    {
        List<CompareResult> results;
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail(spec.StatusLabel, "checking")))
        {
            results = spec.RunCompare(client, req);
        }

        CompareTable.Print(results);
        WriteManifest(spec, req, compareResults: results);
        SyncCommon.NotifySuccess(req.OnSuccess, req.Items, null, compareResults: results);
        throw SyncCommon.ExitFromCompareResults(results);
    }

    private static void RunDelete<TClient>(KindSpec<TClient> spec, SyncRequest req, TClient client)
        where TClient : class, IServiceClient
    {
        spec.ConfirmDelete(client, req);
        List<OpResult> results;
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail(spec.StatusLabel, "deleting")))
        {
            results = spec.RunDelete(client, req);
        }

        SyncCommon.PrintOpResults(results);
        SyncCommon.NotifySuccess(req.OnSuccess, req.Items, null, results);
        throw SyncCommon.ExitFromOpResults(results);
    }

    /// <summary>Cyan <c>GUID: workspaceId:itemId</c> after a create (full GUIDs; a command result).</summary>
    public static void DefaultEchoCreated(OpResult result)
    {
        if (result.Ok && !string.IsNullOrEmpty(result.WorkspaceId) && !string.IsNullOrEmpty(result.ItemId)
            && result.Message.Contains("created", StringComparison.Ordinal))
        {
            Echo.Line($"GUID: {result.WorkspaceId}:{result.ItemId}", Palette.Id);
        }
    }

    /// <summary>Adapt <see cref="SyncCommon.ResolveSyncInputs"/> for one manifest kind.</summary>
    public static ResolveInputsFn StandardResolve(string expectedKind, bool deployCreateOnly = false) =>
        (req, listItems, kindLabel) => req.PackEntries is { } pack
            ? SyncCommon.ResolveLoadedManifest(req.Mode, expectedKind, pack, req.PackPath ?? "pack", req.DryRun, req.Names, deployCreateOnly)
            : SyncCommon.ResolveSyncInputs(
            req.Mode,
            expectedKind,
            req.TargetValues,
            req.OriginValues,
            req.DryRun,
            req.Names,
            req.Manifest,
            deployCreateOnly,
            req.NameFilter,
            listItems,
            kindLabel);

    /// <summary>Shared dry-run remap status line for remap-capable kinds.</summary>
    public static void RemapDryRunNotes(SyncRequest req)
    {
        if (req.MapLine is not null)
        {
            Echo.Line($"remap ok: {req.MapLine}", Palette.Ok);
        }
        else if (req.RemapValues is { Count: > 0 })
        {
            Echo.Line("remap ok: GUID remap file(s) valid", Palette.Ok);
        }
    }

    public static void RequireRemapDeployOnly(SyncRequest req)
    {
        if (req.RemapValues is { Count: > 0 } && req.Mode != CommandMode.Deploy)
        {
            throw SyncCommon.ExitError("--remap / -r is only valid with deploy");
        }
    }
}
