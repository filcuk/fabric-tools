using System.CommandLine;
using FabricTools.Auth;
using FabricTools.Cli.Help;
using FabricTools.Platform;
using FabricTools.Ui;

namespace FabricTools.Cli.Commands;

/// <summary><c>env</c> group (mirrors <c>cli/commands/env.py</c>).</summary>
internal static class EnvCommand
{
    private const string NameHelp = "Variable name (from the supported catalog).";

    /// <summary>Test hook: user-environment store (tests must never write the real one).</summary>
    internal static IUserEnvironmentStore? Store { get; set; }

    public static Command Build()
    {
        var list = new Command("list", "Show supported environment variables and their current values.")
            .WithShortHelp("Show catalogued variables and current values.");
        list.SetAction(_ =>
        {
            EnvInfo.PrintReport(TokenProviders.ServicePrincipalConfigured());
            return ExitCodes.Ok;
        });

        var env = new Command("env", "Manage environment variables.") { list, Set(), Unset() }.InPanel(HelpRenderer.LocalPanel);
        CliApp.ShowHelpWhenBare(env);
        return env;
    }

    private static Command Set()
    {
        var name = new Argument<string>("name") { Description = NameHelp };
        var value = new Argument<string>("value") { Description = "Value to store in the user environment." };
        var command = new Command("set", "Set a supported variable in the Windows user environment.") { name, value }
            .WithShortHelp("<NAME> <VALUE>  Set a catalogued user-environment variable.");
        command.SetAction(parse => Change(() =>
        {
            var text = parse.GetValue(value)!;
            return EnvInfo.FormatSetConfirmation(EnvInfo.SetUserEnv(parse.GetValue(name)!, text, Store), text);
        }));
        return command;
    }

    private static Command Unset()
    {
        var name = new Argument<string>("name") { Description = NameHelp };
        var command = new Command("unset", "Remove a supported variable from the Windows user environment.") { name }
            .WithShortHelp("<NAME>  Remove a catalogued user-environment variable.");
        command.SetAction(parse => Change(() => EnvInfo.FormatUnsetConfirmation(EnvInfo.UnsetUserEnv(parse.GetValue(name)!, Store))));
        return command;
    }

    private static int Change(Func<string> change)
    {
        try
        {
            Echo.Line(change(), Palette.Ok);
            return ExitCodes.Ok;
        }
        catch (EnvException exc)
        {
            Panels.Error(exc.Message);
            return ExitCodes.User;
        }
    }
}
