using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>paginated-report</c> group (mirrors <c>cli/commands/paginated_report.py</c>).</summary>
internal static class PaginatedReportCommand
{
    /// <summary>Test hooks: client factory and environment lookup used by every paginated-report subcommand.</summary>
    internal static Func<PowerBiClient>? MakeClient { get; set; }

    internal static Func<string, string?>? GetEnv { get; set; }

    public static Command Build()
    {
        var paginatedReport = new Command("paginated-report", "Power BI paginated reports (.rdl).").InPanel(HelpRenderer.FabricPanel);
        paginatedReport.Subcommands.Add(Download());
        paginatedReport.Subcommands.Add(Deploy());
        paginatedReport.Subcommands.Add(Compare());
        paginatedReport.Subcommands.Add(Delete());
        CliApp.ShowHelpWhenBare(paginatedReport);
        return paginatedReport;
    }

    private static Command Download()
    {
        var origin = Origin(OriginDownloadHelp);
        var target = Target(TargetDownloadHelp);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDownloadHelp);
        var command = new Command("download", "Download paginated report(s) from Power BI to local .rdl files.")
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
        var command = new Command("deploy", "Deploy paginated report(s) (create or overwrite).")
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

        var command = new Command("compare", "Compare local/remote paginated reports to remote targets.")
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
        var command = new Command("delete", "Delete paginated report(s) in Power BI.")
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

    private static int Run(SyncRequest request) => PaginatedReportSync.RunPaginatedReportCommand(request, MakeClient);
}
