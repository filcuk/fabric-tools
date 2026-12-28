using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Auth;
using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Display;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Ui;
using FabricTools.Xmla;
using static FabricTools.Sync.Kinds.SemanticModelRoleSync;

namespace FabricTools.Sync.Kinds;

/// <summary>Declarative roles commands: <c>role export</c>, <c>role compare</c>, <c>role apply</c>.</summary>
public enum RoleFileAction
{
    Export,
    Compare,
    Apply,
}

/// <summary>One <c>semantic-model role export|compare|apply</c> invocation.</summary>
public sealed class SemanticModelRoleFileRequest
{
    public required RoleFileAction Action { get; init; }

    public IReadOnlyList<string>? OriginValues { get; init; }

    public IReadOnlyList<string>? TargetValues { get; init; }

    public string? NameFilter { get; init; }

    /// <summary>Apply / compare: roles on the model but not in the source are deleted (apply) or shown (compare).</summary>
    public bool Prune { get; init; }

    /// <summary>Export writes members; apply / compare manage them (for roles whose source lists members).</summary>
    public bool IncludeMembers { get; init; }

    public bool Silent { get; init; }

    public bool DryRun { get; init; }

    /// <summary><c>--manifest</c> / <c>-m</c>: alone it loads <c>semantic-model-role</c> entries; with <c>-o</c> / <c>-t</c> it saves them after success.</summary>
    public string? Manifest { get; init; }

    /// <summary>Entries handed over by <c>pack</c> (one kind group); <see cref="Manifest"/> and the CLI values are then unused.</summary>
    public DeploymentManifest? PackEntries { get; init; }

    public Func<string, string?>? GetEnv { get; init; }
}

/// <summary>
/// Roles files (<c>*.roles.json</c>, the <c>role list</c> JSON shape) against deployed models over XMLA. Origins and targets follow
/// the sync contract: export is download-shaped (<c>-o</c> model, optional <c>-t</c> path), compare and apply are deploy-shaped
/// (a roles file or another model as the source, models as targets; apply may broadcast one source to several models).
/// </summary>
public static class SemanticModelRoleFileSync
{
    public const string Suffix = ".roles.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>One resolved item: the target model, its source (file to read / write, or another model) and its scope options.</summary>
    private sealed record Pair(ResolvedModel Model, string? File, ResolvedModel? Origin, bool Prune, bool IncludeMembers);

    /// <summary>A work item with the scope options of its manifest entry (or of the command line).</summary>
    private sealed record Item(WorkItem Work, bool Prune, bool IncludeMembers);

    /// <summary>Map a pack group's sync mode to the roles action; pack delete never reaches here (the group is skipped).</summary>
    public static RoleFileAction ActionFor(CommandMode mode) => mode switch
    {
        CommandMode.Download => RoleFileAction.Export,
        CommandMode.Compare => RoleFileAction.Compare,
        CommandMode.Deploy => RoleFileAction.Apply,
        _ => throw new ManifestException($"{ManifestKinds.SemanticModelRole} entries do not support {mode.ToWord()}"),
    };

    /// <summary>
    /// Entry checks shared by <c>-m</c> and pack validation: each entry names its model (<c>itemId</c>); export entries need a
    /// <c>file</c>; compare / apply entries need a <c>file</c> or an origin model.
    /// </summary>
    public static void ValidateEntries(IReadOnlyList<ManifestEntry> entries, RoleFileAction action, string shown)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Kind != ManifestKinds.SemanticModelRole)
            {
                throw new ManifestException(
                    $"entries[{i}] kind '{entry.Kind}' is not {ManifestKinds.SemanticModelRole} in {shown}; use fabric-tools pack for mixed packs");
            }

            if (string.IsNullOrEmpty(entry.ItemId))
            {
                throw new ManifestException(
                    $"entries[{i}] needs itemId (the semantic model) in {shown}; {ManifestKinds.SemanticModelRole} entries cannot create models");
            }

            if (action == RoleFileAction.Export && !entry.HasFile)
            {
                throw new ManifestException($"entries[{i}] needs file for role export in {shown}");
            }
        }
    }

    public static int RunRoleFileCommand(
        SemanticModelRoleFileRequest request,
        IXmlaRoleClient roleClient,
        Func<FabricClient>? makeClient = null,
        Func<string>? getToken = null,
        CancellationToken cancel = default)
    {
        try
        {
            return Run(request, roleClient, makeClient ?? (() => new FabricClient()), getToken ?? (() => PowerBiToken(request.GetEnv)), cancel);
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

    /// <summary>A path for a roles file: any <c>.json</c> name is kept, a bare stem gets <c>.roles.json</c>.</summary>
    public static string EnsureRolesPath(string path) => LocalPaths.EnsureKindPathSuffix(path, Suffix, [".json", ".JSON"]);

    /// <summary>Roles from a file; any problem is a user error naming the file.</summary>
    public static List<RoleSpec> LoadFile(string path)
    {
        var label = DisplayFormat.FormatLocalPath(path);
        if (!File.Exists(path))
        {
            throw SyncCommon.ExitError($"roles file not found: {label}");
        }

        try
        {
            return RoleJson.FromDocument(JsonNode.Parse(File.ReadAllText(path)));
        }
        catch (Exception exc) when (exc is JsonException or RoleJsonException)
        {
            throw SyncCommon.ExitError($"invalid roles file {label}: {exc.Message}");
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            throw SyncCommon.ExitError($"cannot read roles file {label}: {exc.Message}");
        }
    }

    /// <summary>File text for <paramref name="roles"/>: the normalized, sorted form, members only when asked for.</summary>
    public static string FileText(IEnumerable<RoleSpec> roles, bool includeMembers) =>
        PyJson.Dumps(RoleJson.Document(Export(roles, includeMembers))) + "\n";

    /// <summary>Roles as exported: sorted, normalized, members kept in full (ids and types) when included.</summary>
    private static List<RoleSpec> Export(IEnumerable<RoleSpec> roles, bool includeMembers)
    {
        var list = roles.ToList();
        var full = list.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
        return [.. RolePlan.Normalize(list, includeMembers: false).Select(r => includeMembers
            ? r with { Members = [.. (full[r.Name].Members ?? []).OrderBy(m => m.MemberName, StringComparer.OrdinalIgnoreCase)] }
            : r)];
    }

    private static int Run(
        SemanticModelRoleFileRequest req, IXmlaRoleClient roleClient, Func<FabricClient> makeClient, Func<string> getToken, CancellationToken cancel)
    {
        if (req.Action == RoleFileAction.Apply)
        {
            SyncCommon.EnforceReadonlyMutation("semantic-model role apply", req.DryRun, req.GetEnv);
        }

        if (req.Action == RoleFileAction.Export && req.Prune)
        {
            throw SyncCommon.ExitError("--prune is only for role apply / compare.");
        }

        var (items, client, saveTo) = ResolveItems(req, makeClient);
        try
        {
            var sources = LoadSources(req, items);
            client ??= SyncCommon.OpenClient(makeClient);
            List<Pair> pairs;
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail(StatusLabel, "resolving models")))
            {
                var models = new Dictionary<Target, ResolvedModel>();
                ResolvedModel Model(Target target) =>
                    models.TryGetValue(target, out var known) ? known : models[target] = ResolveModel(client, target);
                pairs = [.. items.Select(item => new Pair(
                    Model(item.Work.Target!),
                    item.Work.File,
                    item.Work.Origin is { } origin ? Model(origin) : null,
                    item.Prune,
                    item.IncludeMembers))];
            }

            if (req.Action == RoleFileAction.Export && pairs.Any(p => p.File is null))
            {
                var paths = LocalPaths.DefaultDownloadPaths(pairs.Select(p => p.Model.ModelName), Suffix);
                pairs = [.. pairs.Select((p, i) => p with { File = paths[i] })];
            }

            var code = req.Action switch
            {
                RoleFileAction.Export => RunExport(req, pairs, roleClient, getToken, cancel),
                RoleFileAction.Compare => RunCompare(req, pairs, sources, roleClient, getToken, cancel),
                _ => RunApply(req, pairs, sources, roleClient, getToken, cancel),
            };
            if (saveTo is not null && code != ExitCodes.Api)
            {
                SaveManifest(saveTo, req, pairs);
            }

            return code;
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
            client?.Dispose();
        }
    }

    /// <summary>
    /// Work items from pack entries, a loaded <c>-m</c>, or <c>-o</c> / <c>-t</c> with the matching sync mode (opening the client
    /// only for <c>workspaceId:*</c>). Returns the manifest path to save afterwards when <c>-m</c> came with <c>-o</c> / <c>-t</c>.
    /// </summary>
    private static (List<Item> Items, FabricClient? Client, string? SaveTo) ResolveItems(SemanticModelRoleFileRequest req, Func<FabricClient> makeClient)
    {
        var hasCli = req.OriginValues is { Count: > 0 } || req.TargetValues is { Count: > 0 };
        if (req.PackEntries is not null || (!hasCli && !string.IsNullOrEmpty(req.Manifest)))
        {
            return (FromEntries(req), null, null);
        }

        var (cliItems, client) = ResolveCli(req, makeClient);
        return ([.. cliItems.Select(w => new Item(w, req.Prune, req.IncludeMembers))], client, hasCli && !string.IsNullOrEmpty(req.Manifest) ? req.Manifest : null);
    }

    private static List<Item> FromEntries(SemanticModelRoleFileRequest req)
    {
        try
        {
            RemoteExpand.ValidateFilterUsage(req.NameFilter, false);
            var path = req.PackEntries is null ? Manifests.Manifest.ResolvePath(req.Manifest!) : null;
            var pack = req.PackEntries ?? Manifests.Manifest.Load(path!);
            ValidateEntries(pack.Entries, req.Action, path is null ? "pack" : DisplayFormat.FormatLocalPath(path));
            return [.. pack.Entries.Select(e => new Item(
                new WorkItem(
                    new Target(e.WorkspaceId, e.ItemId),
                    e.File is null ? null : EnsureRolesPath(e.File),
                    e.HasOrigin ? new Target(e.OriginWorkspaceId!, e.OriginItemId) : null),
                e.Prune || req.Prune,
                e.IncludeMembers || req.IncludeMembers))];
        }
        catch (Exception exc) when (exc is ParseException or ManifestException)
        {
            throw SyncCommon.ExitError(exc.Message);
        }
    }

    /// <summary>Write the command's pairs as <c>semantic-model-role</c> entries (model names as display names).</summary>
    private static void SaveManifest(string manifest, SemanticModelRoleFileRequest req, List<Pair> pairs)
    {
        try
        {
            var items = pairs.Select(p => new WorkItem(
                new Target(p.Model.WorkspaceId, p.Model.ModelId),
                p.File,
                p.Origin is { } o ? new Target(o.WorkspaceId, o.ModelId) : null)).ToList();
            var built = Manifests.Manifest.FromWorkItems(
                items,
                ManifestKinds.SemanticModelRole,
                [.. pairs.Select(p => (string?)p.Model.ModelName)],
                prune: req.Prune,
                includeMembers: req.IncludeMembers);
            var (written, changed) = Manifests.Manifest.Save(manifest, built);
            if (changed)
            {
                Echo.Line($"Wrote manifest: {DisplayFormat.FormatLocalPath(written)}", Palette.Ok);
            }
        }
        catch (ManifestException exc)
        {
            Panels.Warn($"manifest not written: {exc.Message}");
        }
    }

    private static (List<WorkItem> Items, FabricClient? Client) ResolveCli(SemanticModelRoleFileRequest req, Func<FabricClient> makeClient)
    {
        var mode = req.Action switch
        {
            RoleFileAction.Export => CommandMode.Download,
            RoleFileAction.Compare => CommandMode.Compare,
            _ => CommandMode.Deploy,
        };
        FabricClient? client = null;
        ResolvedBundle bundle;
        try
        {
            ResolvedBundle Resolve(Func<string, IEnumerable<JsonObject>>? listItems = null) => SyncCommon.ResolveSyncInputs(
                mode,
                ManifestKinds.SemanticModel,
                req.TargetValues,
                req.OriginValues,
                dryRun: false,
                names: null,
                manifest: null,
                nameFilter: req.NameFilter,
                listItems: listItems,
                kindLabel: SyncCommon.KindExpandLabels[ManifestKinds.SemanticModel]);

            if (SyncCommon.CliNeedsWildcardExpand(req.OriginValues, req.TargetValues, mode, req.NameFilter, ManifestKinds.SemanticModel))
            {
                client = SyncCommon.OpenClient(makeClient);
                using (ActivityStatus.Busy(ActivityStatus.StatusDetail(StatusLabel, "expanding selectors")))
                {
                    bundle = Resolve(SyncCommon.ListItemsFnForKind(ManifestKinds.SemanticModel, client));
                }
            }
            else
            {
                bundle = Resolve();
            }
        }
        catch (Exception exc) when (exc is ParseException or ManifestException)
        {
            client?.Dispose();
            throw SyncCommon.ExitError(exc.Message);
        }

        var items = bundle.Items;
        if (items.Any(i => i.Target is not { ItemId: not null }))
        {
            client?.Dispose();
            throw SyncCommon.ExitError("semantic-model role needs concrete model targets (workspaceId:itemId or workspaceId:*).");
        }

        items = [.. items.Select(i => i.File is null ? i : i with { File = EnsureRolesPath(i.File) })];
        var shared = items.Where(i => i.File is not null).GroupBy(i => Path.GetFullPath(i.File!), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (req.Action == RoleFileAction.Export && shared is not null)
        {
            client?.Dispose();
            throw SyncCommon.ExitError(
                $"role export would write several models to {DisplayFormat.FormatLocalPath(shared.Key)}; give one --target path per model or omit --target.");
        }

        return (items, client);
    }

    /// <summary>Roles files for compare / apply, read and checked before sign-in to XMLA.</summary>
    private static Dictionary<string, List<RoleSpec>> LoadSources(SemanticModelRoleFileRequest req, List<Item> items) =>
        req.Action == RoleFileAction.Export
            ? []
            : items.Where(i => i.Work.File is not null).Select(i => i.Work.File!).Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(f => f, LoadFile, StringComparer.OrdinalIgnoreCase);

    private static string On(ResolvedModel model) =>
        $"semantic model \"{model.ModelName}\" ({DisplayFormat.FormatGuid(model.ModelId)}) in {model.WorkspaceLabel}";

    private static string SourceLabel(Pair pair) =>
        pair.File is { } file ? DisplayFormat.FormatLocalPath(file) : DisplayFormat.FormatItemRef(pair.Origin!.ModelName, pair.Origin.ModelId);

    /// <summary>Read the roles of every model involved, once each; failures are printed and left out.</summary>
    private static Dictionary<ResolvedModel, List<RoleSpec>> ReadAll(
        SemanticModelRoleFileRequest req, IEnumerable<ResolvedModel> models, IXmlaRoleClient roleClient, Func<string> getToken, CancellationToken cancel)
    {
        var outcomes = InvokeEach([.. models.Distinct()], _ => [], roleClient, getToken, req.GetEnv, cancel);
        var read = new Dictionary<ResolvedModel, List<RoleSpec>>();
        foreach (var outcome in outcomes)
        {
            if (outcome.Result is { } result)
            {
                read[outcome.Model] = [.. result.Roles];
            }
            else
            {
                PrintError(outcome.Model, outcome.Error!);
            }
        }

        return read;
    }

    private static int RunExport(
        SemanticModelRoleFileRequest req, List<Pair> pairs, IXmlaRoleClient roleClient, Func<string> getToken, CancellationToken cancel)
    {
        var paths = pairs.Select(p => p.File!).ToList();
        if (req.DryRun)
        {
            for (var i = 0; i < pairs.Count; i++)
            {
                var exists = ConfirmText.PathExists(paths[i]) ? "will be overwritten" : "will be created";
                Echo.Line($"[dry-run] would export roles of {On(pairs[i].Model)} to {DisplayFormat.FormatLocalPath(paths[i])} ({exists})", Palette.Ok);
            }

            return ExitCodes.Ok;
        }

        var existing = paths.Where(ConfirmText.PathExists).ToList();
        if (existing.Count > 0)
        {
            Prompts.ConfirmOrAbort(
                string.Join('\n', ["About to overwrite local roles file(s):", .. existing.Select(p => $"  - {DisplayFormat.FormatLocalPath(p)}"), "Are you sure?"]),
                req.Silent,
                remote: false,
                getEnv: req.GetEnv);
        }

        var read = ReadAll(req, pairs.Select(p => p.Model), roleClient, getToken, cancel);
        var failed = pairs.Any(p => !read.ContainsKey(p.Model));
        for (var i = 0; i < pairs.Count; i++)
        {
            if (!read.TryGetValue(pairs[i].Model, out var roles))
            {
                continue;
            }

            var label = DisplayFormat.FormatLocalPath(paths[i]);
            try
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(paths[i]));
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(paths[i], FileText(roles, pairs[i].IncludeMembers), Utf8NoBom);
                Echo.Line($"{Where(pairs[i].Model)}: wrote {roles.Count} role(s) to {label}", Palette.Ok);
            }
            catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
            {
                Panels.Error($"{Where(pairs[i].Model)}: cannot write {label}: {exc.Message}");
                failed = true;
            }
        }

        return failed ? ExitCodes.Api : ExitCodes.Ok;
    }

    private static int RunCompare(
        SemanticModelRoleFileRequest req,
        List<Pair> pairs,
        Dictionary<string, List<RoleSpec>> sources,
        IXmlaRoleClient roleClient,
        Func<string> getToken,
        CancellationToken cancel)
    {
        if (req.DryRun)
        {
            foreach (var pair in pairs)
            {
                Echo.Line($"[dry-run] would compare roles of {On(pair.Model)} with {SourceLabel(pair)}", Palette.Ok);
            }

            return ExitCodes.Ok;
        }

        var read = ReadAll(req, pairs.Select(p => p.Model).Concat(pairs.Select(p => p.Origin).OfType<ResolvedModel>()), roleClient, getToken, cancel);
        var results = pairs.Select(pair =>
        {
            var targetRef = $"{pair.Model.WorkspaceId}:{pair.Model.ModelId}";
            var header = $"{pair.Model.ModelName} vs {SourceLabel(pair)}";
            if (!read.TryGetValue(pair.Model, out var current) || Source(pair, sources, read) is not { } wanted)
            {
                return new CompareResult(false, false, header, Error: $"{Where(pair.Model)}: roles could not be read", RemoteName: pair.Model.ModelName, LocalName: SourceLabel(pair), TargetRef: targetRef);
            }

            string Text(IEnumerable<RoleSpec> roles) => PyJson.Dumps(RoleJson.Document(roles)) + "\n";
            var (left, right) = RolePlan.CompareViews(current, wanted, pair.Prune, pair.IncludeMembers);
            var origin = pair.File is null ? $"origin:{pair.Origin!.WorkspaceId}:{pair.Origin.ModelId}" : $"origin:{SourceLabel(pair)}";
            return TextCompare.DiffTexts(
                header,
                Text(left),
                Text(right),
                $"target:{targetRef}",
                origin,
                pair.Model.ModelName,
                SourceLabel(pair),
                targetRef);
        }).ToList();

        CompareTable.Print(results);
        return SyncCommon.ExitFromCompareResults(results).Code;
    }

    private static List<RoleSpec>? Source(Pair pair, Dictionary<string, List<RoleSpec>> sources, Dictionary<ResolvedModel, List<RoleSpec>> read) =>
        pair.File is { } file ? sources[file] : read.GetValueOrDefault(pair.Origin!);

    private static int RunApply(
        SemanticModelRoleFileRequest req,
        List<Pair> pairs,
        Dictionary<string, List<RoleSpec>> sources,
        IXmlaRoleClient roleClient,
        Func<string> getToken,
        CancellationToken cancel)
    {
        var read = ReadAll(req, pairs.Select(p => p.Model).Concat(pairs.Select(p => p.Origin).OfType<ResolvedModel>()), roleClient, getToken, cancel);
        var failed = pairs.Any(p => !read.ContainsKey(p.Model) || Source(p, sources, read) is null);
        var plans = new List<(ResolvedModel Model, List<RoleChange> Changes)>();
        foreach (var pair in pairs)
        {
            if (read.TryGetValue(pair.Model, out var current) && Source(pair, sources, read) is { } wanted)
            {
                plans.Add((pair.Model, RolePlan.Diff(current, wanted, pair.Prune, pair.IncludeMembers)));
            }
        }

        foreach (var (model, changes) in plans.Where(p => p.Changes.Count == 0))
        {
            Echo.Line($"{(req.DryRun ? "[dry-run] " : string.Empty)}{Where(model)}: roles already match.", Palette.Ok);
        }

        var work = plans.Where(p => p.Changes.Count > 0).ToList();
        if (req.DryRun)
        {
            foreach (var (model, changes) in work)
            {
                Echo.Line($"[dry-run] would apply {changes.Count} role change(s) to {On(model)}:", Palette.Ok);
                foreach (var change in changes)
                {
                    Echo.Line($"  - {change.Planned}");
                }
            }

            return failed ? ExitCodes.Api : ExitCodes.Ok;
        }

        if (work.Count > 0)
        {
            var lines = new List<string> { "About to change semantic-model roles via XMLA:" };
            foreach (var (model, changes) in work)
            {
                lines.Add($"{On(model)}:");
                lines.AddRange(changes.Select(c => $"  - {c.Planned}"));
            }

            lines.Add("Are you sure?");
            Prompts.ConfirmOrAbort(string.Join('\n', lines), req.Silent, getEnv: req.GetEnv);

            var byModel = work.ToDictionary(p => p.Model, p => p.Changes);
            failed |= PrintOutcomes(InvokeEach([.. byModel.Keys], m => byModel[m], roleClient, getToken, req.GetEnv, cancel), printRoles: false);
        }

        return failed ? ExitCodes.Api : ExitCodes.Ok;
    }
}
