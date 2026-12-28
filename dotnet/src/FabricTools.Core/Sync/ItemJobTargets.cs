using FabricTools.Auth;
using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Display;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>Target flags shared by run / refresh, <c>status</c> and <c>history</c>.</summary>
public sealed record ItemJobSelection(IReadOnlyList<string>? TargetValues, string? Manifest, string? NameFilter);

/// <summary>One resolved item with its display names; <paramref name="Parameters"/> come from its <c>.ftdep</c> entry.</summary>
internal sealed record JobTarget(Target Target, string Name, string Workspace, IReadOnlyList<JobParameter>? Parameters = null)
{
    public string Where => $"{DisplayFormat.FormatItemRef(Name, Target.ItemId)} in {Workspace}";
}

/// <summary>
/// Shared frame of the job commands: check flags, sign in, resolve targets (like delete; manifests are never rewritten), then
/// turn failures into panels and exit codes.
/// </summary>
internal static class ItemJobTargets
{
    private const string MissingTargets =
        "Provide --target / -t with workspace:artifact or workspaceId:*, or --manifest / -m with itemId entries.";

    /// <summary>Run <paramref name="body"/> with a signed-in client; <paramref name="command"/> is the subcommand name.</summary>
    public static int Run(
        ItemJobSpec spec, string command, ItemJobSelection selection, Func<FabricClient>? makeClient, Func<FabricClient, List<JobTarget>, int> body)
    {
        try
        {
            CheckSelection(spec, selection);
            using var client = SyncCommon.OpenClient(makeClient ?? (() => new FabricClient()));
            List<JobTarget> targets;
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail(spec.Noun, "resolving targets")))
            {
                targets = Resolve(spec, command, selection, client);
            }

            return body(client, targets);
        }
        catch (SyncExitException exit)
        {
            return exit.Code;
        }
        catch (Exception exc)
        {
            return ExitCodeFor(exc);
        }
        finally
        {
            ActivityStatus.Clear();
        }
    }

    private static int ExitCodeFor(Exception exc)
    {
        try
        {
            throw exc switch
            {
                ConfirmationAbortedException => SyncCommon.ExitUserAbort(exc),
                AuthException auth => SyncCommon.FailAuth(auth),
                _ => SyncCommon.ExitError(exc.Message, ExitCodes.Api),
            };
        }
        catch (SyncExitException exit)
        {
            return exit.Code;
        }
    }

    /// <summary>Reject missing targets, bad selectors and a stray <c>--filter</c> before signing in.</summary>
    private static void CheckSelection(ItemJobSpec spec, ItemJobSelection selection)
    {
        if (selection.TargetValues is not { Count: > 0 } && string.IsNullOrEmpty(selection.Manifest))
        {
            throw SyncCommon.ExitError(MissingTargets);
        }

        try
        {
            SyncCommon.CliNeedsWildcardExpand(null, selection.TargetValues, CommandMode.Delete, selection.NameFilter, spec.Kind);
        }
        catch (ParseException exc)
        {
            throw SyncCommon.ExitError(exc.Message);
        }
    }

    private static List<JobTarget> Resolve(ItemJobSpec spec, string command, ItemJobSelection selection, FabricClient client)
    {
        ResolvedBundle bundle;
        try
        {
            bundle = SyncCommon.ResolveSyncInputs(
                CommandMode.Delete,
                spec.Kind,
                selection.TargetValues,
                null,
                dryRun: false,
                null,
                selection.Manifest,
                nameFilter: selection.NameFilter,
                listItems: SyncCommon.ListItemsFnForKind(spec.Kind, client),
                kindLabel: SyncCommon.KindExpandLabels[spec.Kind]);
        }
        catch (Exception exc) when (exc is ParseException or ManifestException)
        {
            throw SyncCommon.ExitError(exc.Message);
        }

        if (!bundle.HasTargets || bundle.Items.Count == 0)
        {
            throw SyncCommon.ExitError(MissingTargets);
        }

        var targets = bundle.Items.Select(item => ResolveOne(spec, command, client, item.Target)).ToList();
        var entryParameters = EntryParameters(selection, targets.Count);
        return entryParameters is null ? targets : [.. targets.Select((t, i) => t with { Parameters = entryParameters[i] })];
    }

    /// <summary>
    /// Run parameters of each manifest entry, in target order; <c>null</c> when the targets came from <c>--target</c> (which
    /// wins over <c>--manifest</c>) or no entry has any.
    /// </summary>
    private static List<List<JobParameter>>? EntryParameters(ItemJobSelection selection, int count)
    {
        if (selection.TargetValues is { Count: > 0 } || string.IsNullOrEmpty(selection.Manifest))
        {
            return null;
        }

        var entries = Manifest.Load(Manifest.ResolvePath(selection.Manifest)).Entries;
        return entries.Count != count || entries.All(e => e.Parameters is null)
            ? null
            : [.. entries.Select(e => ItemJobParameters.FromManifest(e.Parameters))];
    }

    private static JobTarget ResolveOne(ItemJobSpec spec, string command, FabricClient client, Target? target)
    {
        if (target?.ItemId is null)
        {
            throw SyncCommon.ExitError($"{spec.Noun} {command} requires concrete targets (workspaceId:itemId or workspaceId:*).");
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
}
