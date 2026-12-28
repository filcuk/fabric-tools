using FabricTools.Compat;
using FabricTools.Sync;

namespace FabricTools.Parsing;

/// <summary>
/// Polymorphic <c>--origin</c> / <c>--target</c> parsing and mode validation (mirrors
/// <c>fabric_tools.parsing</c>; messages are part of the CLI contract).
/// </summary>
public static class EndpointParser
{
    /// <summary>Options that accept comma-separated lists (spaces after commas are common).</summary>
    private static readonly HashSet<string> CsvOptionFlags = new(StringComparer.Ordinal)
    {
        "-t", "--target", "-o", "--origin", "-c", "--cells", "--remap", "-r",
    };

    /// <summary>
    /// Rejoin shell-split <c>--target a, b, c</c> style CSV option values: when a value ends
    /// with <c>,</c> the following non-option tokens belong to the same value.
    /// </summary>
    public static string[] RejoinSpacedCsvArgv(IReadOnlyList<string> argv)
    {
        var result = new List<string>(argv.Count);
        var i = 0;
        while (i < argv.Count)
        {
            var token = argv[i];
            result.Add(token);

            if (token.Contains('=', StringComparison.Ordinal) && token.StartsWith('-'))
            {
                // Already --opt=value (one token); leave as-is.
                i++;
                continue;
            }

            if (CsvOptionFlags.Contains(token) && i + 1 < argv.Count)
            {
                i++;
                var chunks = new List<string> { argv[i] };
                while (i + 1 < argv.Count && IsCsvValueContinuation(argv[i], argv[i + 1]))
                {
                    i++;
                    chunks.Add(argv[i]);
                }

                result.Add(string.Join(' ', chunks));
            }

            i++;
        }

        return [.. result];
    }

    private static bool IsCsvValueContinuation(string prev, string next) =>
        next.Length > 0 && !next.StartsWith('-') && prev.TrimEnd().EndsWith(',');

    /// <summary>Parse values already known to be remotes (e.g. manifests) into targets.</summary>
    public static List<Target> ParseTargetValues(IReadOnlyList<string>? values, bool allowCreate = true)
    {
        if (values is null || values.Count == 0)
        {
            return [];
        }

        var (remotes, paths) = ClassifyEndpointValues(values, "--target", allowCreate);
        if (paths.Count > 0)
        {
            throw new ParseException($"--target expected remote selector(s); got local path(s): {string.Join(", ", paths)}");
        }

        return remotes;
    }

    /// <summary>Parse remote <c>--origin</c> values (workspace:artifact).</summary>
    public static List<Target> ParseOriginValues(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return [];
        }

        var (remotes, paths) = ClassifyEndpointValues(values, "--origin", allowCreate: false);
        if (paths.Count > 0)
        {
            throw new ParseException($"--origin expected remote selector(s); got local path(s): {string.Join(", ", paths)}");
        }

        return remotes;
    }

    /// <summary>Parse repeatable/comma-separated local path values.</summary>
    public static List<string> ParseFileValues(IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            return [];
        }

        return [.. values.SelectMany(SplitCsv).Select(PyPath.Normalize)];
    }

    /// <summary>
    /// Classify <c>--origin</c> or <c>--target</c> values as remotes or paths. Each flag occurrence
    /// must be all remotes or all paths; across occurrences the result must be one kind too.
    /// <paramref name="markFolders"/> keeps folder paths recognisable (see <see cref="LocalPaths.MarkFolder"/>).
    /// </summary>
    public static (List<Target> Remotes, List<string> Paths) ClassifyEndpointValues(
        IReadOnlyList<string>? values,
        string option,
        bool allowCreate,
        SelectorKindCheck? kindCheck = null,
        bool markFolders = false)
    {
        var remotes = new List<Target>();
        var paths = new List<string>();
        if (values is null)
        {
            return (remotes, paths);
        }

        string? kind = null;
        foreach (var raw in values)
        {
            var (pieceRemotes, piecePaths) = ClassifyOneFlagValue(raw, option, allowCreate, kindCheck, markFolders);
            if (pieceRemotes.Count > 0 && piecePaths.Count > 0)
            {
                throw new ParseException($"{option} value mixes remote selectors and local paths: '{raw}'");
            }

            if (pieceRemotes.Count > 0)
            {
                if (kind == "path")
                {
                    throw new ParseException($"{option} cannot mix remote selectors and local paths across repeated flags");
                }

                kind = "remote";
                remotes.AddRange(pieceRemotes);
            }
            else if (piecePaths.Count > 0)
            {
                if (kind == "remote")
                {
                    throw new ParseException($"{option} cannot mix remote selectors and local paths across repeated flags");
                }

                kind = "path";
                paths.AddRange(piecePaths);
            }
        }

        return (remotes, paths);
    }

    /// <summary>
    /// Classify CLI <c>--origin</c> / <c>--target</c> for <paramref name="mode"/>. Deploy allows
    /// workspace-only (create) remotes on either flag. <paramref name="kindCheck"/> validates the
    /// type segment of link selectors (see <see cref="SelectorSlugs"/>).
    /// </summary>
    public static ClassifiedEndpoints ClassifyCliEndpoints(
        IReadOnlyList<string>? originValues,
        IReadOnlyList<string>? targetValues,
        CommandMode mode,
        SelectorKindCheck? kindCheck = null)
    {
        var allowCreate = mode == CommandMode.Deploy;
        var (originRemotes, originPaths) = ClassifyEndpointValues(originValues, "--origin", allowCreate, kindCheck);
        var (targetRemotes, targetPaths) = ClassifyEndpointValues(
            targetValues, "--target", allowCreate, kindCheck, markFolders: mode == CommandMode.Download);
        return new ClassifiedEndpoints(originRemotes, originPaths, targetRemotes, targetPaths);
    }

    /// <summary>
    /// Validate mode rules and return paired work items (internal remote/file/origin shape).
    /// <paramref name="deployCreateOnly"/> requires workspace-only deploy targets (Dataflow Gen1).
    /// </summary>
    public static List<WorkItem> BuildWorkItems(
        CommandMode mode,
        IReadOnlyList<Target> targets,
        IReadOnlyList<string> files,
        IReadOnlyList<Target>? origins = null,
        bool dryRun = false,
        bool deployCreateOnly = false)
    {
        IReadOnlyList<Target> originList = origins ?? [];
        if (dryRun)
        {
            return BuildDryRunItems(mode, targets, files, originList, deployCreateOnly);
        }

        if (targets.Count == 0)
        {
            throw new ParseException("--target is required unless --dry-run is used with --origin only");
        }

        if (mode == CommandMode.Delete)
        {
            if (files.Count > 0 || originList.Count > 0)
            {
                throw new ParseException("delete does not support --origin local paths or remotes");
            }

            RequireItems(targets, mode);
            return [.. targets.Select(t => new WorkItem(t, null))];
        }

        RequireExclusiveSource(files, originList, allowNeither: mode == CommandMode.Download);

        if (mode == CommandMode.Download)
        {
            if (originList.Count > 0)
            {
                throw new ParseException(
                    "download does not support a remote --origin as a second source; use --origin for the remote " +
                    "to pull and optional --target for the local path");
            }

            RequireItems(targets, mode);
            RequireSingleWorkspace(targets, mode);
            if (files.Count == 0)
            {
                // Destination defaults to remote display name + extension at download time.
                return [.. targets.Select(t => new WorkItem(t, null))];
            }

            var pairedFiles = PairSources(targets, files, allowBroadcast: true, kind: "target path");
            return [.. targets.Zip(pairedFiles, (t, f) => new WorkItem(t, f))];
        }

        if (mode == CommandMode.Compare)
        {
            RequireItems(targets, mode);
            if (files.Count > 0)
            {
                RequireSingleWorkspace(targets, mode);
                if (files.Count != targets.Count)
                {
                    throw new ParseException(
                        "compare requires a 1:1 match between --target and --origin " +
                        $"(got {targets.Count} target(s) and {files.Count} origin path(s); broadcast is not allowed)");
                }

                return [.. targets.Zip(files, (t, f) => new WorkItem(t, f))];
            }

            if (originList.Count != targets.Count)
            {
                throw new ParseException(
                    "compare requires a 1:1 match between --target and --origin " +
                    $"(got {targets.Count} target(s) and {originList.Count} origin(s); broadcast is not allowed)");
            }

            return [.. targets.Zip(originList, (t, o) => new WorkItem(t, null, o))];
        }

        // Deploy
        if (deployCreateOnly)
        {
            RequireCreateOnlyDeploy(targets);
        }
        else
        {
            RequireHomogeneousDeploy(targets);
        }

        if (files.Count > 0)
        {
            var pairedFiles = PairSources(targets, files, allowBroadcast: true, kind: "origin path");
            return [.. targets.Zip(pairedFiles, (t, f) => new WorkItem(t, f))];
        }

        var pairedOrigins = PairSources(targets, originList, allowBroadcast: true, kind: "origin");
        return [.. targets.Zip(pairedOrigins, (t, o) => new WorkItem(t, null, o))];
    }

    /// <summary>Build work items from polymorphic CLI <c>--origin</c> / <c>--target</c> values.</summary>
    public static List<WorkItem> BuildWorkItemsFromCli(
        CommandMode mode,
        IReadOnlyList<string>? originValues,
        IReadOnlyList<string>? targetValues,
        bool dryRun,
        bool deployCreateOnly = false) =>
        BuildWorkItemsFromClassified(
            mode, ClassifyCliEndpoints(originValues, targetValues, mode), dryRun, deployCreateOnly);

    /// <summary>Map classified CLI endpoints onto the internal <see cref="WorkItem"/> shape.</summary>
    public static List<WorkItem> BuildWorkItemsFromClassified(
        CommandMode mode, ClassifiedEndpoints classified, bool dryRun, bool deployCreateOnly = false)
    {
        var oRem = classified.OriginRemotes;
        var oPath = classified.OriginPaths;
        var tRem = classified.TargetRemotes;
        var tPath = classified.TargetPaths;
        var word = mode.ToWord();

        if (mode == CommandMode.Delete)
        {
            if (oRem.Count > 0 || oPath.Count > 0 || tPath.Count > 0)
            {
                throw new ParseException("delete only accepts remote --target selector(s)");
            }

            return BuildWorkItems(mode, tRem, [], null, dryRun, deployCreateOnly);
        }

        if (mode == CommandMode.Download)
        {
            if (oPath.Count > 0)
            {
                throw new ParseException("download --origin must be a remote selector (workspace:artifact)");
            }

            if (tRem.Count > 0)
            {
                throw new ParseException(
                    "download --target must be a local path when set (remote to pull belongs in --origin)");
            }

            if (!dryRun && oRem.Count == 0)
            {
                throw new ParseException("download requires --origin remote selector(s)");
            }

            RequireNamedDownloadPaths(tPath);

            // Internal: tracked remote is WorkItem.Target; local dest is WorkItem.File.
            return BuildWorkItems(mode, oRem, tPath, null, dryRun, deployCreateOnly);
        }

        // Deploy / compare: when one side is local and the other remote, infer roles from the
        // endpoint type so download -> compare -> deploy can keep the same -o/-t values.
        // Remote-to-remote stays directional (origin -> target).
        if (oRem.Count > 0 && oPath.Count > 0)
        {
            throw new ParseException("use either a local path or a remote --origin, not both");
        }

        if (tRem.Count > 0 && tPath.Count > 0)
        {
            throw new ParseException("use either a local path or a remote --target, not both");
        }

        if (oPath.Count > 0 && tPath.Count > 0)
        {
            throw new ParseException(
                $"{word} requires a remote selector on one side (cannot use local paths for both --origin and --target)");
        }

        IReadOnlyList<Target> remotes;
        IReadOnlyList<string> paths;
        IReadOnlyList<Target>? origins = null;

        if (oPath.Count > 0 && tRem.Count > 0)
        {
            (remotes, paths) = (tRem, oPath);
        }
        else if (oRem.Count > 0 && tPath.Count > 0)
        {
            (remotes, paths) = (oRem, tPath);
        }
        else if (oRem.Count > 0 && tRem.Count > 0)
        {
            var missing = oRem.Where(o => o.IsCreate).Select(o => o.Label()).ToList();
            if (missing.Count > 0)
            {
                throw new ParseException(
                    $"{word} remote --origin requires workspace:artifact; missing artifact id on: {string.Join(", ", missing)}");
            }

            (remotes, paths, origins) = (tRem, [], oRem);
        }
        else if (oPath.Count > 0)
        {
            (remotes, paths) = ([], oPath);
        }
        else if (tPath.Count > 0)
        {
            (remotes, paths) = ([], tPath);
        }
        else if (tRem.Count > 0)
        {
            (remotes, paths) = (tRem, []);
        }
        else if (oRem.Count > 0)
        {
            (remotes, paths, origins) = ([], [], oRem);
        }
        else
        {
            (remotes, paths) = ([], []);
        }

        if (!dryRun && remotes.Count == 0)
        {
            throw new ParseException($"{word} requires a remote selector on --origin or --target");
        }

        return paths.Count > 0
            ? BuildWorkItems(mode, remotes, paths, null, dryRun, deployCreateOnly)
            : BuildWorkItems(mode, remotes, [], origins, dryRun, deployCreateOnly);
    }

    private static List<WorkItem> BuildDryRunItems(
        CommandMode mode,
        IReadOnlyList<Target> targets,
        IReadOnlyList<string> files,
        IReadOnlyList<Target> origins,
        bool deployCreateOnly)
    {
        if (mode == CommandMode.Delete)
        {
            if (files.Count > 0 || origins.Count > 0)
            {
                throw new ParseException("delete does not support --origin local paths or remotes");
            }

            if (targets.Count == 0)
            {
                throw new ParseException("--dry-run delete requires at least one --target");
            }

            RequireItems(targets, mode);
            return [.. targets.Select(t => new WorkItem(t, null))];
        }

        if (targets.Count == 0 && files.Count == 0 && origins.Count == 0)
        {
            throw new ParseException("--dry-run requires at least one --target or --origin");
        }

        RequireExclusiveSource(files, origins, allowNeither: true);

        if (targets.Count > 0 && (files.Count > 0 || origins.Count > 0))
        {
            return BuildWorkItems(mode, targets, files, origins, dryRun: false, deployCreateOnly);
        }

        if (targets.Count > 0)
        {
            if (mode is CommandMode.Download or CommandMode.Compare)
            {
                RequireItems(targets, mode);
                RequireSingleWorkspace(targets, mode);
            }
            else if (mode == CommandMode.Deploy)
            {
                if (deployCreateOnly)
                {
                    RequireCreateOnlyDeploy(targets);
                }
                else
                {
                    RequireHomogeneousDeploy(targets);
                }
            }

            return [.. targets.Select(t => new WorkItem(t, null))];
        }

        if (files.Count > 0)
        {
            return [.. files.Select(f => new WorkItem(null, f))];
        }

        return [.. origins.Select(o => new WorkItem(null, null, o))];
    }

    /// <summary>
    /// Download <c>--target</c> names the artifact or a folder; a bare drive (<c>C:</c>) is neither.
    /// Checked here so it fails before sign-in.
    /// </summary>
    private static void RequireNamedDownloadPaths(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            if (PyPath.Name(path).Length == 0 && !LocalPaths.IsFolder(path))
            {
                throw new ParseException(
                    $"download --target must name the artifact or a folder: '{path}' (omit --target to use the current folder)");
            }
        }
    }

    private static void RequireExclusiveSource(IReadOnlyList<string> files, IReadOnlyList<Target> origins, bool allowNeither)
    {
        if (files.Count > 0 && origins.Count > 0)
        {
            throw new ParseException("use either a local path or a remote --origin, not both");
        }

        if (!allowNeither && files.Count == 0 && origins.Count == 0)
        {
            throw new ParseException("either a local --origin path or a remote --origin is required");
        }
    }

    private static List<T> PairSources<T>(IReadOnlyList<Target> targets, IReadOnlyList<T> sources, bool allowBroadcast, string kind)
    {
        if (sources.Count == targets.Count)
        {
            return [.. sources];
        }

        if (allowBroadcast && sources.Count == 1 && targets.Count > 1)
        {
            return [.. Enumerable.Repeat(sources[0], targets.Count)];
        }

        var broadcast = allowBroadcast ? $", or one {kind} to broadcast to all targets" : string.Empty;
        throw new ParseException(
            $"target/{kind} count mismatch: {targets.Count} target(s), {sources.Count} {kind}(s). Use equal counts{broadcast}.");
    }

    private static void RequireItems(IReadOnlyList<Target> targets, CommandMode mode)
    {
        var wildcards = targets.Where(t => t.Wildcard).Select(t => t.Label()).ToList();
        if (wildcards.Count > 0)
        {
            throw new ParseException(
                $"{mode.ToWord()} received unexpanded workspace:* selector(s): {string.Join(", ", wildcards)}");
        }

        var missing = targets.Where(t => t.IsCreate).Select(t => t.Label()).ToList();
        if (missing.Count > 0)
        {
            throw new ParseException(
                $"{mode.ToWord()} requires workspace:artifact; missing artifact id on: {string.Join(", ", missing)}");
        }
    }

    private static void RequireSingleWorkspace(IReadOnlyList<Target> targets, CommandMode mode)
    {
        var workspaces = SortedWorkspaces(targets);
        if (workspaces.Count > 1)
        {
            throw new ParseException(
                $"{mode.ToWord()} allows only one workspace; got {workspaces.Count}: {string.Join(", ", workspaces)}");
        }
    }

    private static void RequireHomogeneousDeploy(IReadOnlyList<Target> targets)
    {
        if (targets.Any(t => t.IsCreate) && targets.Any(t => !t.IsCreate))
        {
            throw new ParseException(
                "deploy cannot mix create targets (workspace only) and overwrite targets (workspace:artifact) in one invocation");
        }
    }

    private static void RequireCreateOnlyDeploy(IReadOnlyList<Target> targets)
    {
        var wildcards = targets.Where(t => t.Wildcard).Select(t => t.Label()).ToList();
        if (wildcards.Count > 0)
        {
            throw new ParseException(
                "dataflow-gen1 deploy supports create only (workspace targets); " +
                $"got workspace:* selector(s): {string.Join(", ", wildcards)}");
        }

        var updates = targets.Where(t => !t.IsCreate).Select(t => t.Label()).ToList();
        if (updates.Count > 0)
        {
            throw new ParseException(
                "dataflow-gen1 deploy supports create only (workspace targets); " +
                $"got artifact target(s): {string.Join(", ", updates)}");
        }
    }

    private static (List<Target> Remotes, List<string> Paths) ClassifyOneFlagValue(
        string raw, string option, bool allowCreate, SelectorKindCheck? kindCheck, bool markFolders)
    {
        var pieces = SplitCsv(raw);
        if (pieces.Count == 0)
        {
            throw new ParseException($"empty {option} value");
        }

        var remotes = new List<Target>();
        var paths = new List<string>();
        string? currentWs = null;

        foreach (var piece in pieces)
        {
            var remote = TryParseRemoteToken(piece, allowCreate, currentWs, option, kindCheck);
            if (remote is not null)
            {
                remotes.Add(remote);
                if (!remote.IsCreate)
                {
                    currentWs = remote.WorkspaceId;
                }

                continue;
            }

            if (LooksLikeFailedRemote(piece))
            {
                throw new ParseException($"invalid {option} remote selector: '{piece}'{SelectorPath.FailureHint(piece)}");
            }

            paths.Add(markFolders ? LocalPaths.MarkFolder(piece) : PyPath.Normalize(piece));
            currentWs = null;
        }

        if (remotes.Count > 0 && paths.Count > 0)
        {
            return (remotes, paths);
        }

        if (remotes.Count > 0)
        {
            ValidateSingleWorkspaceOverwrite(remotes, option);
        }

        return (remotes, paths);
    }

    /// <summary>True when <paramref name="piece"/> looks like a remote selector that should not be a path.</summary>
    private static bool LooksLikeFailedRemote(string piece)
    {
        var text = piece.Trim();
        if (SelectorPath.IsWebUrl(text))
        {
            return true;
        }

        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return PyUuid.IsUuid(text);
        }

        return PyUuid.IsUuid(text[..colon].Trim()) && text[(colon + 1)..].Trim().Length > 0;
    }

    private static Target? TryParseRemoteToken(
        string piece, bool allowCreate, string? currentWs, string option, SelectorKindCheck? kindCheck)
    {
        var text = piece.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (SelectorPath.TryParse(text) is { } link)
        {
            if (link.ItemId is not null)
            {
                if (kindCheck is not null && link.Slug is not null)
                {
                    SelectorSlugs.Check(link.Slug, piece, option, kindCheck);
                }

                return new Target(link.WorkspaceId, link.ItemId);
            }

            if (!allowCreate)
            {
                throw new ParseException($"{option} requires workspace:artifact; missing artifact id on '{piece}'");
            }

            return new Target(link.WorkspaceId);
        }

        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
        {
            var workspaceRaw = text[..colon].Trim();
            var itemRaw = text[(colon + 1)..].Trim();
            if (!PyUuid.TryNormalize(workspaceRaw, out var workspaceId))
            {
                return null;
            }

            if (itemRaw.Length == 0)
            {
                if (!allowCreate)
                {
                    throw new ParseException($"{option} requires workspace:artifact; missing artifact id on '{piece}'");
                }

                return new Target(workspaceId);
            }

            if (itemRaw == "*")
            {
                return new Target(workspaceId, null, Wildcard: true);
            }

            return PyUuid.TryNormalize(itemRaw, out var itemId) ? new Target(workspaceId, itemId) : null;
        }

        if (!PyUuid.TryNormalize(text, out var guid))
        {
            return null;
        }

        if (currentWs is not null)
        {
            return new Target(currentWs, guid);
        }

        if (!allowCreate)
        {
            throw new ParseException($"{option} requires workspace:artifact; got '{piece}' (workspace only is not allowed)");
        }

        return new Target(guid);
    }

    private static void ValidateSingleWorkspaceOverwrite(List<Target> targets, string option)
    {
        if (!targets.Any(t => !t.IsCreate))
        {
            return;
        }

        var workspaces = SortedWorkspaces(targets);
        if (workspaces.Count > 1)
        {
            throw new ParseException(
                $"one {option} value may only refer to one workspace for overwrite targets; got {workspaces.Count}: " +
                $"{string.Join(", ", workspaces)}. Use separate flags per workspace.");
        }
    }

    private static List<string> SortedWorkspaces(IEnumerable<Target> targets)
    {
        var workspaces = targets.Select(t => t.WorkspaceId).Distinct(StringComparer.Ordinal).ToList();
        workspaces.Sort(StringComparer.Ordinal);
        return workspaces;
    }

    /// <summary>Comma split with each piece trimmed and empty pieces dropped.</summary>
    public static List<string> SplitCsv(string raw) =>
        [.. raw.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0)];
}
