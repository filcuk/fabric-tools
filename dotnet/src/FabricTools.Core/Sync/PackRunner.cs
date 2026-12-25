using FabricTools.Clients;
using FabricTools.Definitions;
using FabricTools.Display;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>One <c>pack</c> invocation.</summary>
public sealed class PackRequest
{
    public required CommandMode Mode { get; init; }

    public required string Manifest { get; init; }

    public bool Silent { get; init; }

    public bool DryRun { get; init; }

    public IReadOnlyList<string>? RemapValues { get; init; }

    public bool Publish { get; init; }

    public bool IncludeSchedules { get; init; }

    public bool Independent { get; init; }

    public Func<string, string?>? GetEnv { get; init; }
}

/// <summary>
/// Multi-kind <c>.ftdep</c> orchestration (mirrors <c>pack_run.py</c>): entries run as ordered kind groups through the same
/// runners as the kind commands. Unlike Python, groups hand their entries over directly instead of as CLI text, the whole pack
/// is validated before the first group starts, and created item ids are written back (see BREAKING.md).
/// </summary>
public static class PackRunner
{
    public static int RunPackCommand(PackRequest request, Func<FabricClient>? makeClient = null, Func<PowerBiClient>? makePowerBi = null)
    {
        try
        {
            return Run(request, makeClient, makePowerBi);
        }
        catch (SyncExitException exit)
        {
            return exit.Code;
        }
        catch (Exception exc) when (exc is ManifestException or ParseException or GuidMapException)
        {
            Panels.Error(exc.Message);
            return ExitCodes.User;
        }
    }

    private static int Run(PackRequest req, Func<FabricClient>? makeClient, Func<PowerBiClient>? makePowerBi)
    {
        SyncCommon.EnforceReadonlyCommand(req.Mode, req.DryRun, req.GetEnv);
        ValidateFlags(req);

        var path = Manifest.ResolvePath(req.Manifest);
        var pack = Manifest.Load(path);
        var groups = Manifest.GroupPackEntriesByKind(pack.Entries, reverse: req.Mode == CommandMode.Delete);
        Validate(req, pack, groups, path);
        var maps = req.Mode == CommandMode.Deploy ? GuidMaps(req, pack) : null;

        var saved = pack;
        var failed = false;
        foreach (var (kind, entries) in groups)
        {
            Echo.Line($"pack {req.Mode.ToWord()}: {kind} ({entries.Count} entr{(entries.Count == 1 ? "y" : "ies")})", Palette.Ok);
            var sync = new SyncRequest
            {
                Mode = req.Mode,
                Silent = req.Silent,
                DryRun = req.DryRun,
                GetEnv = req.GetEnv,
                PackEntries = pack with { Entries = entries },
                PackPath = path,
                GuidMapsOverride = maps is null ? null : [.. entries.Select(e => maps[e])],
                OnSuccess = success =>
                {
                    if (req.Mode == CommandMode.Deploy && success.OpResults is { } results)
                    {
                        saved = SaveCreatedIds(path, saved, pack, entries, results);
                    }
                },
            };
            if (RunKind(kind, sync, req, makeClient, makePowerBi) == ExitCodes.Ok)
            {
                continue;
            }

            failed = true;
            if (!req.DryRun && req.Mode != CommandMode.Compare)
            {
                // Later kinds may depend on this one. Compare and dry-run change nothing, so they report every kind.
                break;
            }
        }

        return failed ? ExitCodes.User : ExitCodes.Ok;
    }

    private static int RunKind(string kind, SyncRequest sync, PackRequest req, Func<FabricClient>? fabric, Func<PowerBiClient>? powerBi) => kind switch
    {
        ManifestKinds.Notebook => NotebookSync.RunNotebookCommand(sync, makeClient: fabric),
        ManifestKinds.Dataflow => DataflowSync.RunDataflowCommand(sync, req.Publish, fabric),
        ManifestKinds.DataflowGen1 => DataflowGen1Sync.RunDataflowGen1Command(sync, powerBi),
        ManifestKinds.Environment => EnvironmentSync.RunEnvironmentCommand(sync, fabric),
        ManifestKinds.OrgApp => OrgAppSync.RunOrgAppCommand(sync, fabric),
        ManifestKinds.VariableLibrary => VariableLibrarySync.RunVariableLibraryCommand(sync, fabric),
        ManifestKinds.Pipeline => PipelineSync.RunPipelineCommand(sync, req.IncludeSchedules, fabric),
        ManifestKinds.Udf => UdfSync.RunUdfCommand(sync, fabric),
        ManifestKinds.SemanticModel => SemanticModelSync.RunSemanticModelCommand(sync, makeClient: fabric, makePowerBi: powerBi),
        ManifestKinds.Report => ReportSync.RunReportCommand(sync, req.Independent, fabric, powerBi),
        ManifestKinds.PaginatedReport => PaginatedReportSync.RunPaginatedReportCommand(sync, powerBi),
        _ => throw new ManifestException($"unsupported pack entry kind '{kind}'"),
    };

    private static void ValidateFlags(PackRequest req)
    {
        if (req.Mode != CommandMode.Deploy)
        {
            if (req.RemapValues is { Count: > 0 })
            {
                throw SyncCommon.ExitError("--remap / -r is only valid with deploy");
            }

            if (req.Publish)
            {
                throw SyncCommon.ExitError("--publish / -p is only valid with deploy");
            }
        }

        if (req.Mode == CommandMode.Delete && req.IncludeSchedules)
        {
            throw SyncCommon.ExitError("--include-schedules / -i is only valid with download/deploy/compare");
        }

        if (req.Mode == CommandMode.Delete && req.Independent)
        {
            throw SyncCommon.ExitError("--independent / -i is only valid with download/deploy/compare");
        }
    }

    /// <summary>Check every group first, so a bad entry in a later kind cannot stop a half-applied pack.</summary>
    private static void Validate(PackRequest req, DeploymentManifest pack, List<(string Kind, List<ManifestEntry> Entries)> groups, string path)
    {
        if (req.Mode == CommandMode.Delete)
        {
            Manifest.RequireItemIds(pack);
        }

        foreach (var (kind, entries) in groups)
        {
            SyncCommon.ResolveLoadedManifest(
                req.Mode, kind, pack with { Entries = entries }, path, req.DryRun, deployCreateOnly: kind == ManifestKinds.DataflowGen1);
        }
    }

    /// <summary>GUID map per entry; <c>--remap</c> overrides the pack's own refs.</summary>
    private static Dictionary<ManifestEntry, IReadOnlyDictionary<string, string>?> GuidMaps(PackRequest req, DeploymentManifest pack)
    {
        List<GuidMapSpec?> specs;
        if (req.RemapValues is { Count: > 0 })
        {
            var remappable = pack.Entries.Count(e => ManifestKinds.RemapKinds.Contains(e.Kind));
            if (remappable == 0)
            {
                throw new ManifestException(
                    "--remap / -r was set but this pack has no remappable entries "
                    + $"({string.Join(", ", ManifestKinds.RemapKinds.Order(StringComparer.Ordinal))})");
            }

            var given = new Queue<GuidMapSpec?>(GuidMap.Resolve(req.RemapValues, remappable));
            specs = [.. pack.Entries.Select(e => ManifestKinds.RemapKinds.Contains(e.Kind) ? given.Dequeue() : null)];
        }
        else
        {
            specs = Manifest.EntryGuidMaps(pack);
        }

        if (req.DryRun && specs.Any(s => s is { Mapping.Count: > 0 }))
        {
            Echo.Line(
                req.RemapValues is { Count: > 0 }
                    ? "remap ok: CLI --remap / -r overrides pack remap path refs"
                    : $"remap ok: {GuidMap.ConfirmLine(specs)}",
                Palette.Ok);
        }

        // By reference: two entries may hold equal values.
        var maps = new Dictionary<ManifestEntry, IReadOnlyDictionary<string, string>?>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < specs.Count; i++)
        {
            maps[pack.Entries[i]] = specs[i]?.Mapping;
        }

        return maps;
    }

    /// <summary>
    /// Record created <c>itemId</c>s and report <c>semanticModelId</c>s right after each group, so the next deploy overwrites
    /// instead of creating again, even when a later group fails.
    /// </summary>
    private static DeploymentManifest SaveCreatedIds(
        string path, DeploymentManifest saved, DeploymentManifest pack, List<ManifestEntry> group, IReadOnlyList<OpResult> results)
    {
        var entries = saved.Entries.ToList();
        for (var i = 0; i < group.Count && i < results.Count; i++)
        {
            var index = pack.Entries.ToList().FindIndex(e => ReferenceEquals(e, group[i]));
            var result = results[i];
            if (!result.Ok)
            {
                continue;
            }

            entries[index] = entries[index] with
            {
                ItemId = entries[index].ItemId ?? (string.IsNullOrEmpty(result.ItemId) ? null : result.ItemId),
                SemanticModelId = string.IsNullOrEmpty(result.SemanticModelId) ? entries[index].SemanticModelId : result.SemanticModelId,
            };
        }

        if (entries.SequenceEqual(saved.Entries))
        {
            return saved;
        }

        var updated = saved with { Entries = entries };
        try
        {
            var (written, _) = Manifest.Save(path, updated);
            Echo.Line($"Wrote manifest: {DisplayFormat.FormatLocalPath(written)}", Palette.Ok);
        }
        catch (ManifestException exc)
        {
            Panels.Warn($"manifest not written: {exc.Message}");
        }

        return updated;
    }
}
