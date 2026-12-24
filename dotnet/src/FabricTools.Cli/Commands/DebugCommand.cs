using System.CommandLine;
using System.Globalization;
using FabricTools.Auth;
using FabricTools.Clients;
using FabricTools.Ui;
using Spectre.Console;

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

        // .NET-port helper: exercise the real sign-in chain and token cache end to end.
        var auth = new Command("auth", "Sign in and list accessible workspaces (auth smoke test).");
        auth.SetAction(_ => RunAuthSmoke());

        debug.Subcommands.Add(color);
        debug.Subcommands.Add(banner);
        debug.Subcommands.Add(spinner);
        debug.Subcommands.Add(auth);
        CliApp.ShowHelpWhenBare(debug);
        return debug;
    }

    private static int RunAuthSmoke()
    {
        try
        {
            using var client = new FabricClient();
            var started = System.Diagnostics.Stopwatch.StartNew();
            ActivityStatus.Busy(ActivityStatus.StatusDetail("auth", "authenticating"), client.EnsureAuthenticated);
            var authSeconds = started.Elapsed.TotalSeconds;
            var workspaces = ActivityStatus.Busy(ActivityStatus.StatusDetail("inspect", "listing workspaces"), client.ListWorkspaces);
            Consoles.Out.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"auth ok in {authSeconds:0.0}s; {workspaces.Count} workspace(s) accessible"));
            return ExitCodes.Ok;
        }
        catch (AuthException exc)
        {
            if (exc.Canceled)
            {
                Panels.Warn(exc.Message);
                return ExitCodes.User;
            }

            Panels.Error(exc.Message);
            return ExitCodes.User;
        }
        catch (FabricApiException exc)
        {
            Panels.Error(exc.Message);
            return ExitCodes.Api;
        }
    }
}
