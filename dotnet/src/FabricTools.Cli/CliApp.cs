using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using FabricTools.Cli.Commands;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Platform;
using FabricTools.Setup;
using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools.Cli;

/// <summary>Root command and entrypoint (mirrors <c>fabric_tools.cli.app</c>).</summary>
public static class CliApp
{
    public const string ProgramName = "fabric-tools";

    private const string InteractiveOption = "--interactive";

    /// <summary>Click's exit code for usage errors and bare command groups.</summary>
    public const int UsageErrorCode = 2;

    /// <summary>Product version without build metadata (e.g. <c>0.7.0</c>).</summary>
    public static string Version => AppVersion.Current;

    /// <summary>Top-level commands that never call Fabric / Power BI; an invalid endpoint override must not stop them.</summary>
    private static readonly HashSet<string> LocalOnlyCommands = new(StringComparer.Ordinal) { "env", "setup", "manifest" };

    public static int Run(string[] args)
    {
        ConsoleWindow.UseUnicodeOutput();
        var doubleClicked = (args.Length == 0 || args is ["--interactive" or "-i"]) && ConsoleWindow.OpenedByDoubleClick();
        if (doubleClicked && args.Length == 0)
        {
            Echo.Line("Opened without arguments (double-click or empty launch).\nStarting interactive mode.\n");
            args = ["--interactive"];
        }

        try
        {
            return Invoke(args, Console.Out, Console.Error, updates: new BackgroundUpdateCheck());
        }
        finally
        {
            if (doubleClicked)
            {
                ConsoleWindow.PauseBeforeClose();
            }
        }
    }

    /// <summary>
    /// Parse and invoke with explicit writers (tests pass <see cref="StringWriter"/>s). <paramref name="updates"/> adds the
    /// once-a-day update notice after the command; without it nothing is checked.
    /// </summary>
    public static int Invoke(
        string[] args, TextWriter output, TextWriter error, Func<string, string?>? getEnv = null, BackgroundUpdateCheck? updates = null)
    {
        // Unquoted `-t a, b, c` is shell-split; rejoin before parsing (like the Typer entrypoint).
        // `-/t value` / `--/dry-run` disable an option: drop it (and its value) before parsing.
        var root = Build();
        var parse = root.Parse(DisabledOptions.Strip(root, Parsing.EndpointParser.RejoinSpacedCsvArgv(args)));
        if (parse.Action is ParseErrorAction || OptionLikeArgument(parse) is not null)
        {
            return ReportUsageError(parse, ConsoleFor(error));
        }

        // Like the Typer root callback: fail fast (user error, before any request) on an invalid override.
        var top = TopLevelCommand(parse);
        var interactive = parse.GetValue<bool>(InteractiveOption);
        if (interactive ? parse.Action is not (ThemedHelpAction or PrintVersionAction) : top is not null && !LocalOnlyCommands.Contains(top.Name))
        {
            try
            {
                ServiceEndpoints.Resolve(getEnv);
            }
            catch (EndpointException exc)
            {
                ActivityStatus.Clear();
                ConsoleFor(error).Write(Panels.Build(exc.Message, Palette.Error, "Error", "Operation failed."));
                return ExitCodes.User;
            }
        }

        if (interactive && top is not null && parse.Action is not (ThemedHelpAction or PrintVersionAction))
        {
            ConsoleFor(error).Write(Panels.Build(
                "Do not combine --interactive with a subcommand. Use: fabric-tools --interactive", Palette.Error, "Error", "Operation failed."));
            return ExitCodes.User;
        }

        // Setup commands report on updates themselves, and must not recreate a folder that was just uninstalled.
        var notify = updates is not null
            && parse.Action is not (ThemedHelpAction or PrintVersionAction)
            && (interactive || (parse.CommandResult.Command.Subcommands.Count == 0 && top is { Name: not "setup" }));
        if (notify)
        {
            updates!.Start();
        }

        try
        {
            return parse.Invoke(new InvocationConfiguration
            {
                Output = output,
                Error = error,
                EnableDefaultExceptionHandler = true,
            });
        }
        finally
        {
            if (notify && updates!.ConsumeNotice() is { } notice)
            {
                ConsoleFor(error).Write(Panels.Build(notice, Palette.Warn, "Warning", "Warning."));
            }
        }
    }

    public static RootCommand Build()
    {
        var root = new RootCommand(Banner.Subtitle);

        for (var i = root.Options.Count - 1; i >= 0; i--)
        {
            switch (root.Options[i])
            {
                // Replaced below so output is `fabric-tools 0.7.0` and -v works.
                case VersionOption:
                    root.Options.RemoveAt(i);
                    break;

                // Click/Typer accept only --help / -h.
                case HelpOption help:
                    foreach (var alias in help.Aliases.Where(a => a != "-h").ToList())
                    {
                        help.Aliases.Remove(alias);
                    }

                    help.Description = "Show this message and exit.";
                    help.Action = new ThemedHelpAction();
                    break;
            }
        }

        root.Options.Add(new Option<bool>("--version", "-v")
        {
            Description = "Show version and exit.",
            Action = new PrintVersionAction(),
        });

        root.Options.Add(new Option<bool>(InteractiveOption, "-i") { Description = "Guided prompts to build and run a request." });

        // Help lists commands in registration order; keep Python's _BannerGroup._COMMAND_ORDER (setup, manifest, env,
        // pack, inspect, dataflow-gen1, dataflow, environment, notebook, org-app, paginated-report, pipeline, report,
        // semantic-model, udf, variable-library).
        root.Subcommands.Add(SetupCommand.Build());
        root.Subcommands.Add(ManifestCommand.Build());
        root.Subcommands.Add(EnvCommand.Build());
        root.Subcommands.Add(PackCommand.Build());
        root.Subcommands.Add(InspectCommand.Build());
        root.Subcommands.Add(DataflowGen1Command.Build());
        root.Subcommands.Add(DataflowCommand.Build());
        root.Subcommands.Add(EnvironmentCommand.Build());
        root.Subcommands.Add(NotebookCommand.Build());
        root.Subcommands.Add(OrgAppCommand.Build());
        root.Subcommands.Add(PaginatedReportCommand.Build());
        root.Subcommands.Add(PipelineCommand.Build());
        root.Subcommands.Add(ReportCommand.Build());
        root.Subcommands.Add(SemanticModelCommand.Build());
        root.Subcommands.Add(UdfCommand.Build());
        root.Subcommands.Add(VariableLibraryCommand.Build());
        root.Subcommands.Add(DebugCommand.Build());

        // Bare `fabric-tools` lists commands (exit 0).
        root.SetAction(parse => parse.GetValue<bool>(InteractiveOption) ? InteractiveMode.Run() : ShowHelp(parse, ExitCodes.Ok));
        return root;
    }

    private static Command? TopLevelCommand(ParseResult parse)
    {
        Command? top = null;
        for (var result = parse.CommandResult; result is not null; result = result.Parent as CommandResult)
        {
            if (result.Command is RootCommand)
            {
                return top;
            }

            top = result.Command;
        }

        return null;
    }

    /// <summary>Action for command groups: bare invocation prints help and exits 2, like Click.</summary>
    internal static void ShowHelpWhenBare(Command group) => group.SetAction(parse => ShowHelp(parse, UsageErrorCode));

    internal static IAnsiConsole ConsoleFor(TextWriter writer) =>
        writer == Console.Out ? Consoles.Out
        : writer == Console.Error ? Consoles.Err
        : AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(writer) });

    private static int ShowHelp(ParseResult parse, int code)
    {
        WriteHelp(parse);
        return code;
    }

    private static void WriteHelp(ParseResult parse)
    {
        var console = ConsoleFor(parse.InvocationConfiguration.Output);
        var command = parse.CommandResult.Command;
        if (command is RootCommand)
        {
            Banner.Print(Banner.Subtitle, console);
        }

        HelpRenderer.Write(console, command);
    }

    /// <summary>
    /// A positional value that looks like an option, e.g. <c>env set --nope x</c>: System.CommandLine accepts it, Click does not.
    /// After <c>--</c> such values are meant literally.
    /// </summary>
    private static string? OptionLikeArgument(ParseResult parse) =>
        parse.Tokens.Any(t => t.Type == TokenType.DoubleDash)
            ? null
            : parse.CommandResult.Command.Arguments
                .SelectMany(a => parse.GetResult(a)?.Tokens ?? [])
                .Select(t => t.Value)
                .FirstOrDefault(v => v.Length > 1 && v[0] == '-');

    /// <summary>Click-style usage error: Usage line, then an Error panel; exit 2.</summary>
    private static int ReportUsageError(ParseResult parse, IAnsiConsole console)
    {
        var command = parse.CommandResult.Command;
        var missingArgument = command.Arguments.FirstOrDefault(a => a.Arity.MinimumNumberOfValues > 0 && parse.GetResult(a) is not { Tokens.Count: > 0 });
        var missingOption = command.Options.FirstOrDefault(o => o.Required && parse.GetResult(o) is null or OptionResult { Implicit: true });

        // Like Click: an unknown option alone, then the first missing argument, then the first missing option, then the rest.
        List<string> messages;
        if ((OptionLikeArgument(parse) ?? parse.UnmatchedTokens.FirstOrDefault(t => t.StartsWith('-'))) is { } unknown)
        {
            messages = [$"No such option: {unknown}"];
        }
        else if (missingArgument is not null)
        {
            messages = [$"Missing argument '{HelpRenderer.ArgumentName(missingArgument)}'."];
        }
        else if (missingOption is not null)
        {
            messages = [$"Missing option {string.Join(" / ", missingOption.Aliases.Prepend(missingOption.Name))}."];
        }
        else
        {
            var unmatched = parse.UnmatchedTokens;
            messages = [.. UnmatchedTokenMessages(command, unmatched)
                .Concat(parse.Errors.Select(e => e.Message).Where(m => !unmatched.Any(t => m.Contains($"'{t}'", StringComparison.Ordinal))))
                .Distinct()];
        }

        console.Write(new Markup(HelpRenderer.UsageMarkup(command)));
        console.WriteLine();
        var body = messages.Count == 0 ? "Operation failed." : string.Join('\n', messages);
        console.Write(Panels.FromMarkup(Prose.FormatUsageErrorMessage(body), Palette.Error, "Error"));
        return UsageErrorCode;
    }

    /// <summary>
    /// Click reports the first unknown option alone, else the first unknown command, else every
    /// extra argument in one <c>Got unexpected extra argument(s) (a b)</c> line.
    /// </summary>
    internal static IEnumerable<string> UnmatchedTokenMessages(Command command, IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0)
        {
            return [];
        }

        if (tokens.FirstOrDefault(t => t.StartsWith('-')) is { } option)
        {
            return [$"No such option: {option}"];
        }

        return command.Subcommands.Count > 0
            ? [$"No such command {tokens[0]}."]
            : [$"Got unexpected extra argument(s) ({string.Join(' ', tokens)})"];
    }

    private sealed class PrintVersionAction : SynchronousCommandLineAction
    {
        public override bool Terminating => true;

        public override int Invoke(ParseResult parseResult)
        {
            parseResult.InvocationConfiguration.Output.WriteLine($"{ProgramName} {Version}");
            return ExitCodes.Ok;
        }
    }

    private sealed class ThemedHelpAction : SynchronousCommandLineAction
    {
        public override bool Terminating => true;

        public override bool ClearsParseErrors => true;

        public override int Invoke(ParseResult parseResult)
        {
            WriteHelp(parseResult);
            return ExitCodes.Ok;
        }
    }
}
