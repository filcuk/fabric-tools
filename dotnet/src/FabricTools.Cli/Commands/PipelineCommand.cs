using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>pipeline</c> group (mirrors <c>cli/commands/pipeline.py</c>; <c>run</c> arrives with run/refresh).</summary>
internal static class PipelineCommand
{
    private const string IncludeSchedulesDownloadHelp =
        "Include .schedules in the downloaded folder. Default download also removes a leftover local .schedules file.";

    private const string IncludeSchedulesDeployHelp =
        "Sync .schedules from the source. Default is pipeline-only: omit source .schedules; overwrite without this flag "
        + "reattaches each target's existing .schedules.";

    private const string IncludeSchedulesCompareHelp =
        "Include .schedules in the unified diff. Default compares pipeline-content.json only (.platform always excluded).";

    /// <summary>Test hooks: client factory and environment lookup used by every pipeline subcommand.</summary>
    internal static Func<FabricClient>? MakeClient { get; set; }

    internal static Func<string, string?>? GetEnv { get; set; }

    public static Command Build()
    {
        var pipeline = new Command("pipeline", "Fabric DataPipeline items.").InPanel(HelpRenderer.FabricPanel);
        pipeline.Subcommands.Add(Download());
        pipeline.Subcommands.Add(Deploy());
        pipeline.Subcommands.Add(Compare());
        pipeline.Subcommands.Add(Delete());
        pipeline.Subcommands.Add(ItemJobCommand.Build(
            ItemJobSpecs.PipelineRun, "Run DataPipeline(s) on demand; waits and shows activity progress.", () => MakeClient, () => GetEnv));
        pipeline.Subcommands.Add(ItemJobCommand.BuildStatus(ItemJobSpecs.PipelineRun, () => MakeClient));
        pipeline.Subcommands.Add(ItemJobCommand.BuildHistory(ItemJobSpecs.PipelineRun, () => MakeClient));
        pipeline.Subcommands.Add(ItemJobCommand.BuildWatch(ItemJobSpecs.PipelineRun, () => MakeClient));
        CliApp.ShowHelpWhenBare(pipeline);
        return pipeline;
    }

    private static Command Download()
    {
        var origin = Origin(OriginDownloadHelp);
        var target = Target(TargetDownloadHelp);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDownloadHelp);
        var schedules = IncludeSchedules(IncludeSchedulesDownloadHelp);
        var command = new Command("download", "Download DataPipeline definition(s) from Fabric to local folders.")
        {
            origin, target, manifest, filter, silent, dryRun, schedules,
        };
        command.SetAction(parse => Run(
            new SyncRequest
            {
                GetEnv = GetEnv,
                Mode = CommandMode.Download,
                TargetValues = Values(parse, target),
                OriginValues = Values(parse, origin),
                Silent = parse.GetValue(silent),
                DryRun = parse.GetValue(dryRun),
                NameFilter = parse.GetValue(filter),
                Manifest = parse.GetValue(manifest),
            },
            parse.GetValue(schedules)));
        return command;
    }

    private static Command Deploy()
    {
        var target = Target(TargetDeployHelp);
        var origin = Origin(OriginDeployHelp);
        var name = Name();
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDeployHelp);
        var schedules = IncludeSchedules(IncludeSchedulesDeployHelp);
        var remap = Remap();
        var command = new Command("deploy", "Deploy DataPipeline definition(s) (create or overwrite).")
        {
            target, origin, name, manifest, filter, silent, dryRun, schedules, remap,
        };
        command.SetAction(parse => Run(
            new SyncRequest
            {
                GetEnv = GetEnv,
                Mode = CommandMode.Deploy,
                TargetValues = Values(parse, target),
                OriginValues = Values(parse, origin),
                Silent = parse.GetValue(silent),
                DryRun = parse.GetValue(dryRun),
                NameFilter = parse.GetValue(filter),
                Names = Values(parse, name),
                Manifest = parse.GetValue(manifest),
                RemapValues = Values(parse, remap),
            },
            parse.GetValue(schedules)));
        return command;
    }

    private static Command Compare()
    {
        var target = Target(TargetCompareHelp);
        var origin = Origin(OriginCompareHelp);
        var manifest = Manifest();
        var filter = Filter();
        var dryRun = DryRun(DryRunCompareHelp);
        var schedules = IncludeSchedules(IncludeSchedulesCompareHelp);
        var command = new Command("compare", "Compare local/remote DataPipeline definitions to remote targets.")
        {
            target, origin, manifest, filter, dryRun, schedules,
        };
        command.SetAction(parse => Run(
            new SyncRequest
            {
                GetEnv = GetEnv,
                Mode = CommandMode.Compare,
                TargetValues = Values(parse, target),
                OriginValues = Values(parse, origin),
                Silent = true,
                DryRun = parse.GetValue(dryRun),
                NameFilter = parse.GetValue(filter),
                Manifest = parse.GetValue(manifest),
            },
            parse.GetValue(schedules)));
        return command;
    }

    private static Command Delete()
    {
        var target = Target(TargetDeleteHelp);
        var manifest = Manifest(ManifestDeleteHelp);
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDeleteHelp);
        var command = new Command("delete", "Soft-delete DataPipeline item(s) in Fabric.")
        {
            target, manifest, filter, silent, dryRun,
        };
        command.SetAction(parse => Run(new SyncRequest
        {
            GetEnv = GetEnv,
            Mode = CommandMode.Delete,
            TargetValues = Values(parse, target),
            Silent = parse.GetValue(silent),
            DryRun = parse.GetValue(dryRun),
            NameFilter = parse.GetValue(filter),
            Manifest = parse.GetValue(manifest),
        }));
        return command;
    }

    private static Option<bool> IncludeSchedules(string help) => Flag("--include-schedules", "-i", OptionHelp(help));

    private static int Run(SyncRequest request, bool includeSchedules = false) =>
        PipelineSync.RunPipelineCommand(request, includeSchedules, MakeClient);
}
