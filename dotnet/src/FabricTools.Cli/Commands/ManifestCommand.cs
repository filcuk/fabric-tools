using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Manifests;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>manifest</c> group (mirrors <c>cli/commands/manifest.py</c>).</summary>
internal static class ManifestCommand
{
    public static Command Build()
    {
        var manifest = new Command("manifest", "Manage deployment manifests (.ftdep).") { Inspect(), List(), Delete(), Move() }
            .InPanel(HelpRenderer.LocalPanel);
        CliApp.ShowHelpWhenBare(manifest);
        return manifest;
    }

    private static Command Inspect()
    {
        var path = Manifest("Manifest stem/path (.ftdep), or a folder of manifests. Omit to inspect the current folder.");
        var command = new Command("inspect", "Show one-line summaries for a folder, or the full contents of one manifest.") { path }
            .WithShortHelp("[-m <PATH>]  Summaries for a folder, or dump one manifest.");
        command.SetAction(parse => ManifestCommands.Inspect(parse.GetValue(path)));
        return command;
    }

    private static Command List()
    {
        var command = new Command("list", "List .ftdep filenames in the current folder.");
        command.SetAction(_ => ManifestCommands.List());
        return command;
    }

    private static Command Delete()
    {
        var path = RequiredText("--manifest", "-m", "Deployment manifest stem or path (.ftdep) to delete locally.");
        var filter = Filter();
        var silent = Silent();
        var command = new Command("delete", "Delete a local deployment manifest file (not a Fabric item).") { path, filter, silent }
            .WithShortHelp("-m <manifest>  Delete a local .ftdep file.");
        command.SetAction(parse => ManifestCommands.Delete(parse.GetValue(path)!, parse.GetValue(filter), parse.GetValue(silent)));
        return command;
    }

    private static Command Move()
    {
        var destination = new Argument<string>("destination") { Description = "Destination stem or path (.ftdep). Parent folders are created." };
        var path = RequiredText("--manifest", "-m", "Deployment manifest stem or path (.ftdep) to move.");
        var silent = Silent();
        var command = new Command("move", "Move or rename a local deployment manifest file.") { destination, path, silent }
            .WithShortHelp("-m <manifest> <DEST>  Move or rename a local .ftdep file.");
        command.SetAction(parse => ManifestCommands.Move(parse.GetValue(path)!, parse.GetValue(destination)!, parse.GetValue(silent)));
        return command;
    }
}
