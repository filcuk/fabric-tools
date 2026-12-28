using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>notebook</c> group (mirrors <c>cli/commands/notebook.py</c>; <c>run</c> arrives with run/refresh).</summary>
internal static class NotebookCommand
{
    private const string CellsHelp =
        "(optional, overwrite .ipynb only) 1-based cell indices to replace (e.g. 1,3,5 or 1, 3, 5). " +
        "Single notebook only; whole cells including outputs. Requires a local --origin .ipynb (not a remote origin).";

    /// <summary>Test hooks: client factory and environment lookup used by every notebook subcommand.</summary>
    internal static Func<FabricClient>? MakeClient { get; set; }

    internal static Func<string, string?>? GetEnv { get; set; }

    public static Command Build()
    {
        var notebook = new Command("notebook", "Fabric notebooks.").InPanel(HelpRenderer.FabricPanel);
        notebook.Subcommands.Add(Download());
        notebook.Subcommands.Add(Deploy());
        notebook.Subcommands.Add(Compare());
        notebook.Subcommands.Add(Delete());
        notebook.Subcommands.Add(ItemJobCommand.Build(
            ItemJobSpecs.NotebookRun, "Run notebook(s) on demand; waits for completion unless --no-wait.", () => MakeClient, () => GetEnv));
        notebook.Subcommands.Add(ItemJobCommand.BuildStatus(ItemJobSpecs.NotebookRun, () => MakeClient));
        notebook.Subcommands.Add(ItemJobCommand.BuildHistory(ItemJobSpecs.NotebookRun, () => MakeClient));
        notebook.Subcommands.Add(ItemJobCommand.BuildWatch(ItemJobSpecs.NotebookRun, () => MakeClient));
        CliApp.ShowHelpWhenBare(notebook);
        return notebook;
    }

    private static Command Download()
    {
        var origin = Origin(OriginDownloadHelp);
        var target = Target(TargetDownloadHelp);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDownloadHelp);
        var command = new Command("download", "Download notebook(s) from Fabric to local files.")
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
        var cells = Multi("--cells", "-c", CellsHelp);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDeployHelp);
        var remap = Remap();
        var command = new Command("deploy", "Deploy notebook(s) from local files or a Fabric origin (create or overwrite).")
        {
            target, origin, name, cells, manifest, filter, silent, dryRun, remap,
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
            cells: Values(parse, cells)));
        return command;
    }

    private static Command Compare()
    {
        var target = Target(TargetCompareHelp);
        var origin = Origin(OriginCompareHelp);
        var manifest = Manifest();
        var filter = Filter();
        var dryRun = DryRun(DryRunCompareHelp);

        // Typer declares this as a plain flag defaulting to True, so outputs are always included (kept for parity).
        var includeOutputs = Flag("--include-outputs", "-i", OptionHelp("For .ipynb diffs, include cell outputs."), defaultValue: true)
            .ShowDefault("True");
        var command = new Command("compare", "Compare local/remote notebooks to remote targets.")
        {
            target, origin, manifest, filter, dryRun, includeOutputs,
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
            ignoreOutputs: !parse.GetValue(includeOutputs)));
        return command;
    }

    private static Command Delete()
    {
        var target = Target(TargetDeleteHelp);
        var manifest = Manifest(ManifestDeleteHelp);
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDeleteHelp);
        var command = new Command("delete", "Soft-delete notebook(s) in Fabric.")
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

    private static int Run(SyncRequest request, IReadOnlyList<string>? cells = null, bool ignoreOutputs = false)
    {
        return NotebookSync.RunNotebookCommand(request, cells, ignoreOutputs, MakeClient);
    }
}
