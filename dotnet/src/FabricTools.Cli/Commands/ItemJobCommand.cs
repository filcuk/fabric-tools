using System.CommandLine;
using FabricTools.Clients;
using FabricTools.Sync;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>run</c> / <c>refresh</c> subcommand shared by the kinds that support it.</summary>
internal static class ItemJobCommand
{
    /// <summary>The factories are read on each invocation, so the group's test hooks apply.</summary>
    public static Command Build(
        ItemJobSpec spec, string description, Func<Func<FabricClient>?> makeClient, Func<Func<string, string?>?> getEnv, Func<Func<PowerBiClient>?>? makePowerBi = null)
    {
        var target = Target(TargetJobHelp);
        var manifest = Manifest(ManifestJobHelp);
        var filter = Filter(FilterJobHelp);
        var silent = Silent();
        var dryRun = DryRun(DryRunJobHelp);
        var noWait = Flag("--no-wait", "-w", NoWaitHelp);
        var command = new Command(spec.Verb, description)
        {
            target, manifest, filter, silent, dryRun, noWait,
        };
        command.SetAction(parse => ItemJobRunner.RunItemJobCommand(
            spec,
            new ItemJobRequest
            {
                TargetValues = Values(parse, target),
                Manifest = parse.GetValue(manifest),
                NameFilter = parse.GetValue(filter),
                Silent = parse.GetValue(silent),
                DryRun = parse.GetValue(dryRun),
                NoWait = parse.GetValue(noWait),
                GetEnv = getEnv(),
            },
            makeClient(),
            makePowerBi?.Invoke()));
        return command;
    }

    /// <summary><c>status</c>: latest run of each item.</summary>
    public static Command BuildStatus(ItemJobSpec spec, Func<Func<FabricClient>?> makeClient, Func<Func<PowerBiClient>?>? makePowerBi = null)
    {
        var target = Target(TargetJobHelp);
        var manifest = Manifest(ManifestJobHelp);
        var filter = Filter(FilterJobHelp);
        var command = new Command("status", $"Show the latest {spec.Verb} of each {spec.Label}.") { target, manifest, filter };
        command.SetAction(parse => ItemJobHistory.RunStatusCommand(
            spec,
            new ItemJobSelection(Values(parse, target), parse.GetValue(manifest), parse.GetValue(filter)),
            makeClient(),
            makePowerBi?.Invoke()));
        return command;
    }

    /// <summary><c>history</c>: recent runs of each item.</summary>
    public static Command BuildHistory(ItemJobSpec spec, Func<Func<FabricClient>?> makeClient, Func<Func<PowerBiClient>?>? makePowerBi = null)
    {
        var target = Target(TargetJobHelp);
        var manifest = Manifest(ManifestJobHelp);
        var filter = Filter(FilterJobHelp);
        var limit = Limit(LimitHistoryHelp, ItemJobHistory.DefaultLimit);
        var command = new Command("history", $"List recent {spec.Label} {spec.Verb} history, newest first.") { target, manifest, filter, limit };
        command.SetAction(parse => ItemJobHistory.RunHistoryCommand(
            spec,
            new ItemJobSelection(Values(parse, target), parse.GetValue(manifest), parse.GetValue(filter)),
            parse.GetValue(limit),
            makeClient(),
            makePowerBi?.Invoke()));
        return command;
    }

    /// <summary><c>watch</c>: wait for runs that are already going.</summary>
    public static Command BuildWatch(ItemJobSpec spec, Func<Func<FabricClient>?> makeClient, Func<Func<PowerBiClient>?>? makePowerBi = null)
    {
        var target = Target(TargetJobHelp);
        var manifest = Manifest(ManifestJobHelp);
        var filter = Filter(FilterJobHelp);
        var job = Single("--job", "-j", JobWatchHelp);
        var command = new Command("watch", $"Wait for {spec.Label} {spec.Verb}(s) already in progress; starts nothing.") { target, manifest, filter, job };
        command.SetAction(parse => ItemJobWatch.RunWatchCommand(
            spec,
            new ItemJobSelection(Values(parse, target), parse.GetValue(manifest), parse.GetValue(filter)),
            parse.GetValue(job),
            makeClient(),
            makePowerBi?.Invoke()));
        return command;
    }
}
