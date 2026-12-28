using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>dataflow</c> group (mirrors <c>cli/commands/dataflow.py</c>; <c>refresh</c> arrives with run/refresh).</summary>
internal static class DataflowCommand
{
    private const string PublishHelp =
        "After successful create/update, run Fabric Apply Changes (prepare for refresh; same preparation as UI Save). User identity only.";

    /// <summary>Test hooks: client factory and environment lookup used by every notebook subcommand.</summary>
    internal static Func<FabricClient>? MakeClient { get; set; }

    internal static Func<string, string?>? GetEnv { get; set; }

    public static Command Build()
    {
        var dataflow = new Command("dataflow", "Fabric Dataflow Gen2 items.").InPanel(HelpRenderer.FabricPanel);
        dataflow.Subcommands.Add(Download());
        dataflow.Subcommands.Add(Deploy());
        dataflow.Subcommands.Add(Compare());
        dataflow.Subcommands.Add(Delete());
        dataflow.Subcommands.Add(ItemJobCommand.Build(
            ItemJobSpecs.DataflowRefresh, "Refresh Dataflow Gen2 item(s), applying saved changes first if needed.", () => MakeClient, () => GetEnv));
        dataflow.Subcommands.Add(ItemJobCommand.BuildStatus(ItemJobSpecs.DataflowRefresh, () => MakeClient));
        dataflow.Subcommands.Add(ItemJobCommand.BuildHistory(ItemJobSpecs.DataflowRefresh, () => MakeClient));
        dataflow.Subcommands.Add(ItemJobCommand.BuildWatch(ItemJobSpecs.DataflowRefresh, () => MakeClient));
        CliApp.ShowHelpWhenBare(dataflow);
        return dataflow;
    }

    private static Command Download()
    {
        var origin = Origin(OriginDownloadHelp);
        var target = Target(TargetDownloadHelp);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDownloadHelp);
        var command = new Command("download", "Download Dataflow Gen2 definition(s) from Fabric to local folders.")
        {
            origin, target, manifest, filter, silent, dryRun,
        };
        command.SetAction(parse => Run(new SyncRequest
        {
            GetEnv = GetEnv,
            Mode = CommandMode.Download,
            TargetValues = Values(parse, target),
            OriginValues = Values(parse, origin),
            Silent = parse.GetValue(silent),
            DryRun = parse.GetValue(dryRun),
            NameFilter = parse.GetValue(filter),
            Manifest = parse.GetValue(manifest),
        }));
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
        var remap = Remap();
        var publish = Flag("--publish", "-p", OptionHelp(PublishHelp));
        var command = new Command("deploy", "Deploy Dataflow Gen2 definition(s) (create or overwrite).")
        {
            target, origin, name, manifest, filter, silent, dryRun, remap, publish,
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
            publish: parse.GetValue(publish)));
        return command;
    }

    private static Command Compare()
    {
        var target = Target(TargetCompareHelp);
        var origin = Origin(OriginCompareHelp);
        var manifest = Manifest();
        var filter = Filter();
        var dryRun = DryRun(DryRunCompareHelp);

        var command = new Command("compare", "Compare local/remote Dataflow Gen2 definitions to remote targets.")
        {
            target, origin, manifest, filter, dryRun,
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
            }));
        return command;
    }

    private static Command Delete()
    {
        var target = Target(TargetDeleteHelp);
        var manifest = Manifest(ManifestDeleteHelp);
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDeleteHelp);
        var command = new Command("delete", "Soft-delete Dataflow Gen2 item(s) in Fabric.")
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

    private static int Run(SyncRequest request, bool publish = false) =>
        DataflowSync.RunDataflowCommand(request, publish, MakeClient);
}
