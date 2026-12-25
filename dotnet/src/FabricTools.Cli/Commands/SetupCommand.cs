using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Setup;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>setup</c> group (mirrors <c>cli/commands/setup.py</c>).</summary>
internal static class SetupCommand
{
    /// <summary>Test hook: tests must never reach the real install, PATH or GitHub.</summary>
    internal static SetupContext? Context { get; set; }

    public static Command Build()
    {
        var setup = new Command("setup", "Manage fabric-tools installation and updates.") { Install(), Uninstall(), Status(), Clean(), Update() }
            .InPanel(HelpRenderer.LocalPanel);
        CliApp.ShowHelpWhenBare(setup);
        return setup;
    }

    private static SetupContext Current => Context ?? new SetupContext();

    private static Command Install()
    {
        var command = new Command("install", "Install fabric-tools into a stable folder and register it for your user account.");
        command.SetAction(_ => SetupCommands.Install(Current));
        return command;
    }

    private static Command Uninstall()
    {
        var keep = Flag("--keep-files", null, OptionHelp("Leave installed files in place; only remove PATH registration."));
        var command = new Command("uninstall", "Remove fabric-tools registration (and installed files by default).") { keep }
            .WithShortHelp("[--keep-files]  Remove registration (and files by default).");
        command.SetAction(parse => SetupCommands.Uninstall(Current, parse.GetValue(keep)));
        return command;
    }

    private static Command Status()
    {
        var command = new Command("status", "Show whether fabric-tools is installed and registered.");
        command.SetAction(_ => SetupCommands.Status(Current));
        return command;
    }

    private static Command Clean()
    {
        var command = new Command("clean", "Remove the portable one-file extract cache (keeps the installed app).");
        command.SetAction(_ => SetupCommands.Clean(Current));
        return command;
    }

    private static Command Update()
    {
        var check = Flag("--check", "-c", "Check GitHub Releases for a newer fabric-tools version (no install).");
        var silent = Flag("--silent", "-s", OptionHelp("Skip confirmation prompts when downloading/installing."));
        var command = new Command("update", "Check for a newer release, or download and install it.") { check, silent }
            .WithShortHelp("[-c] [-s]  Check for a newer release, or download and install it.");
        command.SetAction(parse =>
            parse.GetValue(check) ? SetupCommands.CheckForUpdate(Current) : SetupCommands.Update(Current, parse.GetValue(silent)));
        return command;
    }
}
