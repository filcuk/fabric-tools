using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>report</c> group (mirrors <c>cli/commands/report.py</c>).</summary>
internal static class ReportCommand
{
    /// <summary>Test hooks: client factory and environment lookup used by every report subcommand.</summary>
    internal static Func<FabricClient>? MakeClient { get; set; }

    internal static Func<PowerBiClient>? MakePowerBi { get; set; }

    internal static Func<string, string?>? GetEnv { get; set; }

    public static Command Build()
    {
        var report = new Command("report", "Fabric report items.").InPanel(HelpRenderer.FabricPanel);
        report.Subcommands.Add(Download());
        report.Subcommands.Add(Deploy());
        report.Subcommands.Add(Compare());
        report.Subcommands.Add(Delete());
        CliApp.ShowHelpWhenBare(report);
        return report;
    }

    private static Command Download()
    {
        var origin = Origin(OriginDownloadHelp);
        var target = Target(TargetDownloadHelp);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDownloadHelp);
        var excludeModel = ExcludeModel();
        var command = new Command("download", "Download report(s) from Fabric (joined model by default when packable).")
        {
            origin, target, manifest, filter, silent, dryRun, excludeModel,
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
            parse.GetValue(excludeModel)));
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
        var excludeModel = ExcludeModel();
        var command = new Command("deploy", "Deploy report(s) (create or overwrite; joined model by default).")
        {
            target, origin, name, manifest, filter, silent, dryRun, excludeModel,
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
            },
            parse.GetValue(excludeModel)));
        return command;
    }

    private static Command Compare()
    {
        var target = Target(TargetCompareHelp);
        var origin = Origin(OriginCompareHelp);
        var manifest = Manifest();
        var filter = Filter();
        var dryRun = DryRun(DryRunCompareHelp);
        var excludeModel = ExcludeModel();
        var command = new Command("compare", "Compare local/remote report folders to remote targets (not .pbix).")
        {
            target, origin, manifest, filter, dryRun, excludeModel,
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
            parse.GetValue(excludeModel)));
        return command;
    }

    private static Command Delete()
    {
        var target = Target(TargetDeleteHelp);
        var manifest = Manifest(ManifestDeleteHelp);
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDeleteHelp);
        var command = new Command("delete", "Delete report(s) only (upstream model left intact when known).")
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

    private static Option<bool> ExcludeModel() =>
        Flag("--exclude-model", "-e", OptionHelp("Report-only: do not join/download/deploy a packable semantic model."));

    private static int Run(SyncRequest request, bool excludeModel = false) =>
        ReportSync.RunReportCommand(request, excludeModel, MakeClient, MakePowerBi);
}
