using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>semantic-model</c> group (mirrors <c>cli/commands/semantic_model.py</c>).</summary>
internal static class SemanticModelCommand
{
    /// <summary>Test hooks: client factory and environment lookup used by every semantic-model subcommand.</summary>
    internal static Func<FabricClient>? MakeClient { get; set; }

    internal static Func<PowerBiClient>? MakePowerBi { get; set; }

    internal static Func<string, string?>? GetEnv { get; set; }

    public static Command Build()
    {
        var model = new Command("semantic-model", "Fabric semantic model items.").InPanel(HelpRenderer.FabricPanel);
        model.Subcommands.Add(Download());
        model.Subcommands.Add(Deploy());
        model.Subcommands.Add(Compare());
        model.Subcommands.Add(Delete());
        CliApp.ShowHelpWhenBare(model);
        return model;
    }

    private static Command Download()
    {
        var origin = Origin(OriginDownloadHelp);
        var target = Target(TargetDownloadHelp);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDownloadHelp);
        var command = new Command("download", "Download semantic model definition(s) from Fabric to local folders.")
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
        var independent = Flag(
            "--independent",
            "-i",
            OptionHelp("Model-only when the source also packages a report (reserved for thick .pbix skipReport; no-op for folders today)."));
        var command = new Command("deploy", "Deploy semantic model definition(s) (create or overwrite).")
        {
            target, origin, name, manifest, filter, silent, dryRun, independent,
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
            parse.GetValue(independent)));
        return command;
    }

    private static Command Compare()
    {
        var target = Target(TargetCompareHelp);
        var origin = Origin(OriginCompareHelp);
        var manifest = Manifest();
        var filter = Filter();
        var dryRun = DryRun(DryRunCompareHelp);

        var command = new Command("compare", "Compare local/remote semantic model definitions to remote targets.")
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
        var command = new Command("delete", "Soft-delete semantic model(s); service cascades dependent reports.")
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

    private static int Run(SyncRequest request, bool independent = false) =>
        SemanticModelSync.RunSemanticModelCommand(request, independent, MakeClient, MakePowerBi);
}
