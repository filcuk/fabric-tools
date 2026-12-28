using System.Text.Json.Nodes;
using FabricTools.Auth;
using FabricTools.Clients;
using FabricTools.Definitions;
using FabricTools.Display;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>
/// Ends a sync command with an exit code (Typer's <c>typer.Exit</c>). Thrown by the exit helpers below and
/// turned into the return value by <see cref="SyncOrchestrator.RunSyncCommand{TClient}"/>.
/// </summary>
public sealed class SyncExitException(int code) : Exception($"exit {code}")
{
    public int Code { get; } = code;
}

/// <summary>Validated <c>-t</c> / <c>-o</c> / <c>-m</c> inputs for one sync invocation.</summary>
public sealed record ResolvedBundle(
    List<WorkItem> Items,
    IReadOnlyList<string?>? ResolvedNames,
    bool HasTargets,
    bool HasFiles,
    bool HasOrigins);

/// <summary>Shared sync helpers: exits, auth, read-only, input resolution, manifests (mirrors <c>sync/common.py</c>).</summary>
public static class SyncCommon
{
    /// <summary>Fabric item <c>type</c> per kind for <c>workspaceId:*</c> expansion.</summary>
    private static readonly Dictionary<string, string> FabricItemTypes = new(StringComparer.Ordinal)
    {
        [ManifestKinds.Notebook] = "Notebook",
        [ManifestKinds.Dataflow] = "Dataflow",
        [ManifestKinds.Pipeline] = "DataPipeline",
        [ManifestKinds.Udf] = "UserDataFunction",
        [ManifestKinds.Report] = "Report",
        [ManifestKinds.OrgApp] = "OrgApp",
        [ManifestKinds.VariableLibrary] = "VariableLibrary",
        [ManifestKinds.Environment] = "Environment",
        [ManifestKinds.SemanticModel] = "SemanticModel",
    };

    /// <summary>Kind label used in <c>workspaceId:*</c> expansion messages.</summary>
    public static readonly IReadOnlyDictionary<string, string> KindExpandLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [ManifestKinds.Notebook] = "Notebook",
        [ManifestKinds.Dataflow] = "Dataflow",
        [ManifestKinds.DataflowGen1] = "dataflow-gen1",
        [ManifestKinds.Pipeline] = "DataPipeline",
        [ManifestKinds.Udf] = "UserDataFunction",
        [ManifestKinds.Report] = "Report",
        [ManifestKinds.OrgApp] = "OrgApp",
        [ManifestKinds.VariableLibrary] = "VariableLibrary",
        [ManifestKinds.Environment] = "Environment",
        [ManifestKinds.SemanticModel] = "SemanticModel",
        [ManifestKinds.SemanticModelRole] = "SemanticModel",
        [ManifestKinds.PaginatedReport] = "PaginatedReport",
    };

    /// <summary>Print an Error panel and end the command (never returns).</summary>
    public static SyncExitException ExitError(string? message, int code = ExitCodes.User)
    {
        var text = (message ?? string.Empty).Trim();
        Panels.Error(text.Length == 0 ? "Operation failed." : text);
        throw new SyncExitException(code);
    }

    /// <summary>Print a Warning panel and end the command (never returns).</summary>
    public static SyncExitException ExitWarn(string? message, int code = ExitCodes.User)
    {
        var text = (message ?? string.Empty).Trim();
        Panels.Warn(text.Length == 0 ? Panels.AbortMessage : text);
        throw new SyncExitException(code);
    }

    /// <summary>Exit for a declined or interrupted confirmation.</summary>
    public static SyncExitException ExitUserAbort(Exception? exc = null) =>
        ExitWarn(exc is ConfirmationAbortedException ? exc.Message : Panels.AbortMessage);

    /// <summary>Short auth failure: Warning when the user canceled sign-in, Error otherwise.</summary>
    public static SyncExitException FailAuth(AuthException exc) =>
        exc.Canceled ? ExitWarn(exc.Message) : ExitError(exc.Message);

    /// <summary>Run <see cref="IServiceClient.EnsureAuthenticated"/> with a clean exit on <see cref="AuthException"/>.</summary>
    public static void AuthenticateClient(IServiceClient client)
    {
        try
        {
            client.EnsureAuthenticated();
        }
        catch (AuthException exc)
        {
            throw FailAuth(exc);
        }
    }

    /// <summary>Exit when <c>FABRIC_TOOLS_READONLY</c> blocks <paramref name="mode"/> (unless dry-run).</summary>
    public static void EnforceReadonlyCommand(CommandMode mode, bool dryRun, Func<string, string?>? getEnv = null)
    {
        try
        {
            ReadOnlyGuard.EnsureCommandAllowed(mode, dryRun, getEnv);
        }
        catch (ReadOnlyException exc)
        {
            throw ExitError(exc.Message);
        }
    }

    /// <summary>Exit when <c>FABRIC_TOOLS_READONLY</c> blocks a named change outside <see cref="CommandMode"/> (unless dry-run).</summary>
    public static void EnforceReadonlyMutation(string action, bool dryRun, Func<string, string?>? getEnv = null)
    {
        try
        {
            ReadOnlyGuard.EnsureMutationAllowed(action, dryRun, getEnv);
        }
        catch (ReadOnlyException exc)
        {
            throw ExitError(exc.Message);
        }
    }

    /// <summary>Create and sign in a client under the <c>authenticating</c> spinner.</summary>
    public static TClient OpenClient<TClient>(Func<TClient> makeClient)
        where TClient : class, IServiceClient
    {
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("auth", "authenticating")))
        {
            var client = makeClient();
            AuthenticateClient(client);
            return client;
        }
    }

    /// <summary>
    /// GUID maps for deploy / deploy dry-run. CLI <c>--remap</c> wins; otherwise pack/entry <c>remap</c>
    /// refs from <paramref name="manifest"/> when <paramref name="expectedKind"/> is set.
    /// </summary>
    public static List<GuidMapSpec?> ResolveDeployGuidMaps(
        IReadOnlyList<string>? remapValues,
        int targetCount,
        bool hasTargets,
        string? manifest = null,
        string? expectedKind = null)
    {
        if (remapValues is { Count: > 0 })
        {
            try
            {
                if (hasTargets && targetCount > 0)
                {
                    return GuidMap.Resolve(remapValues, targetCount);
                }

                // Validate maps load even when dry-run has no targets yet.
                foreach (var piece in remapValues.SelectMany(raw => raw.Split(',')).Select(p => p.Trim()).Where(p => p.Length > 0))
                {
                    GuidMap.Load(piece);
                }

                return [];
            }
            catch (GuidMapException exc)
            {
                throw ExitError(exc.Message);
            }
        }

        if (!string.IsNullOrEmpty(manifest) && expectedKind is not null && hasTargets && targetCount > 0)
        {
            try
            {
                var path = Manifest.ResolvePath(manifest);
                if (!File.Exists(path))
                {
                    return [];
                }

                return Manifest.EntryGuidMaps(Manifest.Load(path), expectedKind);
            }
            catch (ManifestException exc)
            {
                throw ExitError(exc.Message);
            }
        }

        return [];
    }

    /// <summary>
    /// Resolve polymorphic <c>--origin</c> / <c>--target</c> from the CLI and/or a deployment manifest.
    /// When CLI remotes include <c>workspaceId:*</c>, <paramref name="listItems"/> lists one workspace
    /// (client already authenticated); <paramref name="nameFilter"/> applies to every wildcard side.
    /// </summary>
    public static ResolvedBundle ResolveSyncInputs(
        CommandMode mode,
        string expectedKind,
        IReadOnlyList<string>? targetValues,
        IReadOnlyList<string>? originValues,
        bool dryRun,
        IReadOnlyList<string?>? names,
        string? manifest,
        bool deployCreateOnly = false,
        string? nameFilter = null,
        Func<string, IEnumerable<JsonObject>>? listItems = null,
        string? kindLabel = null)
    {
        var hasCli = targetValues is { Count: > 0 } || originValues is { Count: > 0 };

        if (mode == CommandMode.Delete)
        {
            if (originValues is { Count: > 0 })
            {
                throw new ParseException("delete only accepts remote --target selector(s)");
            }

            if (targetValues is { Count: > 0 })
            {
                var classified = EndpointParser.ClassifyCliEndpoints(null, targetValues, mode, new SelectorKindCheck(expectedKind));
                var wildcard = RemoteExpand.ClassifiedHasWildcard(classified);
                RemoteExpand.ValidateFilterUsage(nameFilter, wildcard);
                if (wildcard)
                {
                    classified = Expand(classified, listItems, nameFilter, kindLabel);
                }

                var deleteItems = EndpointParser.BuildWorkItemsFromClassified(mode, classified, dryRun, deployCreateOnly);
                return new ResolvedBundle(deleteItems, null, true, false, false);
            }

            RemoteExpand.ValidateFilterUsage(nameFilter, false);
            if (!string.IsNullOrEmpty(manifest))
            {
                var deletePath = Manifest.ResolvePath(manifest);
                return ResolveLoadedManifest(mode, expectedKind, Manifest.Load(deletePath), deletePath, dryRun);
            }

            return new ResolvedBundle(EndpointParser.BuildWorkItems(mode, [], [], dryRun: dryRun), null, false, false, false);
        }

        if (hasCli)
        {
            var classified = EndpointParser.ClassifyCliEndpoints(originValues, targetValues, mode, new SelectorKindCheck(expectedKind));
            var wildcard = RemoteExpand.ClassifiedHasWildcard(classified);
            RemoteExpand.ValidateFilterUsage(nameFilter, wildcard);
            if (wildcard)
            {
                if (deployCreateOnly)
                {
                    throw new ParseException(
                        "dataflow-gen1 deploy does not support workspace:* (create-only; use concrete workspace targets)");
                }

                classified = Expand(classified, listItems, nameFilter, kindLabel);
            }

            var items = EndpointParser.BuildWorkItemsFromClassified(mode, classified, dryRun, deployCreateOnly);
            return new ResolvedBundle(
                items,
                names,
                items.Any(i => i.Target is not null),
                items.Any(i => i.File is not null),
                items.Any(i => i.Origin is not null));
        }

        RemoteExpand.ValidateFilterUsage(nameFilter, false);

        if (!string.IsNullOrEmpty(manifest))
        {
            var path = Manifest.ResolvePath(manifest);
            return ResolveLoadedManifest(mode, expectedKind, Manifest.Load(path), path, dryRun, names, deployCreateOnly);
        }

        var none = EndpointParser.BuildWorkItemsFromCli(mode, null, null, dryRun, deployCreateOnly);
        return new ResolvedBundle(none, names, false, false, false);
    }

    /// <summary>Work items of an already loaded single-kind manifest; <paramref name="path"/> only labels errors.</summary>
    public static ResolvedBundle ResolveLoadedManifest(
        CommandMode mode,
        string expectedKind,
        DeploymentManifest loaded,
        string path,
        bool dryRun,
        IReadOnlyList<string?>? names = null,
        bool deployCreateOnly = false)
    {
        if (mode == CommandMode.Delete)
        {
            return new ResolvedBundle(Manifest.DeleteTargetsFrom(loaded, expectedKind), null, true, false, false);
        }

        var (loadedItems, manifestNames) = Manifest.WorkItemsFrom(loaded, expectedKind);
        var targets = loadedItems.Where(i => i.Target is not null).Select(i => i.Target!).ToList();
        var files = loadedItems.Where(i => i.File is not null).Select(i => i.File!).ToList();
        var origins = loadedItems.Where(i => i.Origin is not null).Select(i => i.Origin!).ToList();
        if (targets.Count != loadedItems.Count)
        {
            throw new ManifestException($"manifest {path} has incomplete entries (need workspace on each)");
        }

        if (files.Count > 0 && origins.Count > 0)
        {
            throw new ManifestException($"manifest {path} mixes file and origin entries in one load");
        }

        if (files.Count == 0 && origins.Count == 0)
        {
            throw new ManifestException($"manifest {path} has incomplete entries (need file or origin on each)");
        }

        if (files.Count > 0 && files.Count != loadedItems.Count)
        {
            throw new ManifestException($"manifest {path} has incomplete entries (need file on each)");
        }

        if (origins.Count > 0 && origins.Count != loadedItems.Count)
        {
            throw new ManifestException($"manifest {path} has incomplete entries (need origin on each)");
        }

        var items = EndpointParser.BuildWorkItems(mode, targets, files, origins, dryRun, deployCreateOnly);
        IReadOnlyList<string?> effectiveNames = names is { Count: > 0 } ? names : manifestNames;
        return new ResolvedBundle(items, effectiveNames, targets.Count > 0, files.Count > 0, origins.Count > 0);
    }

    private static ClassifiedEndpoints Expand(
        ClassifiedEndpoints classified,
        Func<string, IEnumerable<JsonObject>>? listItems,
        string? nameFilter,
        string? kindLabel)
    {
        if (listItems is null || string.IsNullOrEmpty(kindLabel))
        {
            throw new ParseException("workspace:* requires an authenticated client before expand");
        }

        try
        {
            return RemoteExpand.ExpandClassified(classified, listItems, nameFilter, kindLabel);
        }
        catch (ExpandException exc)
        {
            throw new ParseException(exc.Message);
        }
    }

    /// <summary>
    /// Validate selectors and <c>--filter</c>, and report whether <c>workspaceId:*</c> needs an API expand.
    /// Runs once before sign-in, so it is where link selectors of <paramref name="expectedKind"/> warn about
    /// unrecognised type segments.
    /// </summary>
    public static bool CliNeedsWildcardExpand(
        IReadOnlyList<string>? originValues,
        IReadOnlyList<string>? targetValues,
        CommandMode mode,
        string? nameFilter,
        string? expectedKind = null)
    {
        if (originValues is not { Count: > 0 } && targetValues is not { Count: > 0 })
        {
            RemoteExpand.ValidateFilterUsage(nameFilter, false);
            return false;
        }

        var kindCheck = expectedKind is null ? null : new SelectorKindCheck(expectedKind, Panels.Warn);
        var classified = EndpointParser.ClassifyCliEndpoints(originValues, targetValues, mode, kindCheck);
        var wildcard = RemoteExpand.ClassifiedHasWildcard(classified);
        RemoteExpand.ValidateFilterUsage(nameFilter, wildcard);
        return wildcard;
    }

    /// <summary>Workspace → item rows callback for wildcard expansion of <paramref name="kind"/>.</summary>
    public static Func<string, IEnumerable<JsonObject>> ListItemsFnForKind(string kind, IServiceClient client)
    {
        if (kind == ManifestKinds.DataflowGen1 && client is PowerBiClient gen1)
        {
            return gen1.ListDataflows;
        }

        if (kind == ManifestKinds.PaginatedReport && client is PowerBiClient paginated)
        {
            return workspaceId => paginated.ListReports(workspaceId)
                .Where(row => row["reportType"] is JsonValue v && v.TryGetValue<string>(out var t) && t == "PaginatedReport")
                .ToList();
        }

        if (!FabricItemTypes.TryGetValue(kind, out var itemType) || client is not FabricClient fabric)
        {
            throw new ParseException($"workspace:* is not supported for kind {kind}");
        }

        return workspaceId => fabric.ListItems(workspaceId, itemType);
    }

    /// <summary>
    /// Deploy display names: one <c>--name</c> broadcast or one per target; otherwise the local
    /// stem via <paramref name="displayNameFromPath"/>; empty for origin create (resolved at deploy).
    /// </summary>
    public static List<string> ResolveDeployNames(
        IReadOnlyList<WorkItem> items,
        IReadOnlyList<string?>? names,
        Func<string, string> displayNameFromPath)
    {
        if (names is { Count: > 0 } && names.Count != 1 && names.Count != items.Count)
        {
            throw new ParseException($"--name count must be 1 or match target count ({items.Count}); got {names.Count}");
        }

        var resolved = new List<string>();
        for (var index = 0; index < items.Count; index++)
        {
            string? chosen = null;
            if (names is { Count: > 0 })
            {
                chosen = names.Count == 1 ? names[0] : names[index];
            }

            if (!string.IsNullOrEmpty(chosen))
            {
                resolved.Add(chosen);
            }
            else if (items[index].File is { } file)
            {
                resolved.Add(displayNameFromPath(file));
            }
            else
            {
                resolved.Add(string.Empty);
            }
        }

        return resolved;
    }

    /// <summary>Call <paramref name="onSuccess"/> when every result succeeded.</summary>
    public static void NotifySuccess(
        Action<SyncSuccess>? onSuccess,
        IReadOnlyList<WorkItem> items,
        IReadOnlyList<string>? displayNames,
        IReadOnlyList<OpResult>? opResults = null,
        IReadOnlyList<CompareResult>? compareResults = null)
    {
        if (onSuccess is null
            || (opResults is not null && !opResults.All(r => r.Ok))
            || (compareResults is not null && !compareResults.All(r => r.Ok)))
        {
            return;
        }

        onSuccess(new SyncSuccess(items, displayNames, opResults, compareResults));
    }

    /// <summary>
    /// Rewrite the <c>.ftdep</c> when <c>-m</c> is set and the operation or dry-run succeeded. Skips the write
    /// (and the "Wrote manifest" line) when content is unchanged; keeps pack/entry <c>remap</c> refs. When the run
    /// resolved no display names (download / compare), each entry keeps its existing <c>displayName</c>, and without new
    /// <c>semanticModelId</c>s its existing one (deliberate divergence from Python, which dropped both; see BREAKING.md).
    /// </summary>
    public static void WriteManifestAfterSuccess(
        string? manifest,
        IReadOnlyList<WorkItem> items,
        IReadOnlyList<string>? displayNames,
        IReadOnlyList<OpResult>? opResults = null,
        IReadOnlyList<CompareResult>? compareResults = null,
        string kind = ManifestKinds.Notebook,
        IReadOnlyList<string?>? semanticModelIds = null)
    {
        if (string.IsNullOrEmpty(manifest)
            || (opResults is not null && !opResults.All(r => r.Ok))
            || (compareResults is not null && !compareResults.All(r => r.Ok)))
        {
            return;
        }

        var overrides = opResults is not null ? Manifest.ItemIdOverridesFromResults(opResults) : null;
        var smOverrides = semanticModelIds;
        if (opResults is not null && kind == ManifestKinds.Report)
        {
            var fromResults = Manifest.SemanticModelIdOverridesFromResults(opResults);
            if (fromResults.Any(id => !string.IsNullOrEmpty(id)))
            {
                smOverrides = fromResults;
            }
        }

        var (packRemap, entryRemaps, entryNames, entryModelIds, entryParameters) = RefsFromExistingManifest(manifest, items.Count);
        var names = displayNames is not null ? [.. displayNames] : entryNames;
        smOverrides ??= entryModelIds;
        string path;
        bool written;
        try
        {
            var built = Manifest.FromWorkItems(items, kind, names, overrides, smOverrides, packRemap, entryRemaps, entryParameters);
            (path, written) = Manifest.Save(manifest, built);
        }
        catch (ManifestException exc)
        {
            Panels.Warn($"manifest not written: {exc.Message}");
            return;
        }

        if (written)
        {
            Echo.Line($"Wrote manifest: {DisplayFormat.FormatLocalPath(path)}", Palette.Ok);
        }
    }

    /// <summary>
    /// Pack remap plus per-entry remap refs, display names, <c>semanticModelId</c>s and run parameters of an existing
    /// <c>.ftdep</c> (entries only when counts align).
    /// </summary>
    private static (
        string? PackRemap,
        List<string?>? EntryRemaps,
        List<string?>? EntryNames,
        List<string?>? EntryModelIds,
        List<JsonObject?>? EntryParameters) RefsFromExistingManifest(
        string manifest, int entryCount)
    {
        var path = Manifest.ResolvePath(manifest);
        if (!File.Exists(path))
        {
            return (null, null, null, null, null);
        }

        DeploymentManifest loaded;
        try
        {
            loaded = Manifest.Load(path);
        }
        catch (ManifestException)
        {
            return (null, null, null, null, null);
        }

        return loaded.Entries.Count != entryCount
            ? (loaded.Remap, null, null, null, null)
            : (loaded.Remap,
               loaded.Entries.Select(e => e.Remap).ToList(),
               loaded.Entries.Select(e => e.DisplayName).ToList(),
               loaded.Entries.Select(e => e.SemanticModelId).ToList(),
               loaded.Entries.Select(e => e.Parameters).ToList());
    }

    /// <summary>Green line per success, Error panel per failure.</summary>
    public static void PrintOpResults(IEnumerable<OpResult> results)
    {
        foreach (var result in results)
        {
            if (result.Ok)
            {
                Echo.Line(result.Message, Palette.Ok);
            }
            else
            {
                Panels.Error(result.Message);
            }
        }
    }

    public static SyncExitException ExitFromOpResults(IEnumerable<OpResult> results) =>
        new(results.All(r => r.Ok) ? ExitCodes.Ok : ExitCodes.Api);

    /// <summary>Api when any compare failed, User when any differs, Ok otherwise.</summary>
    public static SyncExitException ExitFromCompareResults(IReadOnlyList<CompareResult> results) =>
        new(results.Any(r => !r.Ok) ? ExitCodes.Api
            : results.Any(r => !r.Identical) ? ExitCodes.User
            : ExitCodes.Ok);
}

/// <summary>What a successful sync hands to its <c>on_success</c> callback (interactive manifest save).</summary>
public sealed record SyncSuccess(
    IReadOnlyList<WorkItem> Items,
    IReadOnlyList<string>? DisplayNames,
    IReadOnlyList<OpResult>? OpResults,
    IReadOnlyList<CompareResult>? CompareResults);
