using System.CommandLine;
using FabricTools.Ui;

namespace FabricTools.Cli.Commands;

/// <summary>Hidden <c>debug</c> group (mirrors <c>cli/commands/debug.py</c>; xmla-roles ports in a later phase).</summary>
internal static class DebugCommand
{
    public static Command Build()
    {
        var debug = new Command("debug", "Internal debug helpers.") { Hidden = true };

        var color = new Command("color", "Print the CLI colour palette swatch.");
        color.SetAction(_ =>
        {
            Banner.PrintColorSwatch();
            return ExitCodes.Ok;
        });

        var banner = new Command("banner", "Print an example of each CLI banner panel.");
        banner.SetAction(_ =>
        {
            Panels.PrintSwatch();
            return ExitCodes.Ok;
        });

        var spinner = new Command("spinner", "Run an example activity spinner.");
        spinner.SetAction(_ =>
        {
            ActivityStatus.RunSwatch();
            return ExitCodes.Ok;
        });

        debug.Subcommands.Add(color);
        debug.Subcommands.Add(banner);
        debug.Subcommands.Add(spinner);
        CliApp.ShowHelpWhenBare(debug);
        return debug;
    }
}
