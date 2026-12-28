using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>dataflow-gen1</c> group (mirrors <c>cli/commands/dataflow_gen1.py</c>).</summary>
internal static class DataflowGen1Command
{
    private static readonly string TargetDeployGen1Help = ConditionalRequiredHelp(
        $"{HelpProse.Metavar("workspace GUID")} (create only). Repeatable or comma-separated (spaces after commas OK).");

    private static readonly string NameDeployGen1Help = OptionHelp(
        "Display name written into model.json before import. Defaults to file stem or origin display name.");

    /// <summary>Test hooks: client factory and environment lookup used by every dataflow-gen1 subcommand.</summary>
    internal static Func<PowerBiClient>? MakeClient { get; set; }

    internal static Func<string, string?>? GetEnv { get; set; }

    public static Command Build()
    {
        var dataflowGen1 = new Command("dataflow-gen1", "Power BI Dataflow Gen1 items.").InPanel(HelpRenderer.FabricPanel);
        dataflowGen1.Subcommands.Add(Download());
        dataflowGen1.Subcommands.Add(Deploy());
        dataflowGen1.Subcommands.Add(Compare());
        dataflowGen1.Subcommands.Add(Delete());
        CliApp.ShowHelpWhenBare(dataflowGen1);
        return dataflowGen1;
    }

    private static Command Download()
    {
        var origin = Origin(OriginDownloadHelp);
        var target = Target(TargetDownloadHelp);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDownloadHelp);
        var command = new Command("download", "Download Dataflow Gen1 model.json from Power BI.")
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
        var target = Target(TargetDeployGen1Help);
        var origin = Origin(OriginDeployHelp);
        var name = Name(NameDeployGen1Help);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDeployHelp);
        var command = new Command("deploy", "Create Dataflow Gen1 in Power BI (create only; no overwrite).")
        {
            target, origin, name, manifest, filter, silent, dryRun,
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
            }));
        return command;
    }

    private static Command Compare()
    {
        var target = Target(TargetCompareHelp);
        var origin = Origin(OriginCompareHelp);
        var manifest = Manifest();
        var filter = Filter();
        var dryRun = DryRun(DryRunCompareHelp);

        var command = new Command("compare", "Compare local/remote Dataflow Gen1 definitions to remote targets.")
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
        var command = new Command("delete", "Delete Dataflow Gen1 item(s) in Power BI.")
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

    private static int Run(SyncRequest request) => DataflowGen1Sync.RunDataflowGen1Command(request, MakeClient);
}
