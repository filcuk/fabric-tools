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
}
