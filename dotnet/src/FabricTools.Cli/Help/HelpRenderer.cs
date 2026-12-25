using System.CommandLine;
using System.Runtime.CompilerServices;
using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools.Cli.Help;

/// <summary>
/// Typer-style help (description, Usage line, Options / command panels) rendered with
/// Spectre and the DESIGN.md palette. System.CommandLine's own help builder is internal
/// and cannot be themed, so every <c>--help</c> goes through here.
/// </summary>
internal static class HelpRenderer
{
    public const string DefaultPanel = "Commands";
    public const string LocalPanel = "Local";
    public const string FabricPanel = "Fabric";

    private static readonly ConditionalWeakTable<Command, string> Panels = new();
    private static readonly ConditionalWeakTable<Option, string> Defaults = new();
    private static readonly ConditionalWeakTable<Command, string> ShortHelp = new();

    /// <summary>Put <paramref name="command"/> in a named commands panel of its parent's help.</summary>
    public static T InPanel<T>(this T command, string panel)
        where T : Command
    {
        Panels.AddOrUpdate(command, panel);
        return command;
    }

    /// <summary>Text for the parent's command list when it differs from the description (Typer <c>short_help</c>).</summary>
    public static T WithShortHelp<T>(this T command, string text)
        where T : Command
    {
        ShortHelp.AddOrUpdate(command, text);
        return command;
    }

    /// <summary>Show <c>[default: <paramref name="shown"/>]</c> after the option's help (Typer's shown default).</summary>
    public static T ShowDefault<T>(this T option, string shown)
        where T : Option
    {
        Defaults.AddOrUpdate(option, shown);
        return option;
    }

    public static void Write(IAnsiConsole console, Command command)
    {
        var isRoot = command is RootCommand;
        if (!isRoot && !string.IsNullOrWhiteSpace(command.Description))
        {
            console.WriteLine();
            console.Write(new Markup(" " + HelpProse.ToMarkup(command.Description.Trim())));
            console.WriteLine();
        }

        console.WriteLine();
        console.Write(new Markup(" " + UsageMarkup(command)));
        console.WriteLine();
        console.WriteLine();

        if (command.Arguments.Count > 0)
        {
            console.Write(ArgumentsPanel(command.Arguments));
        }

        var options = VisibleOptions(command).ToList();
        if (options.Count > 0)
        {
            console.Write(OptionsPanel(options));
        }

        foreach (var group in VisibleSubcommands(command).GroupBy(PanelOf))
        {
            console.Write(CommandsPanel(group.Key, group.ToList()));
        }
    }

    /// <summary>Usage markup: <c>Usage: fabric-tools debug [OPTIONS] COMMAND [ARGS]...</c>.</summary>
    public static string UsageMarkup(Command command)
    {
        var path = string.Join(' ', CommandPath(command));
        var parts = new List<string>
        {
            $"[{Palette.Dim.ToMarkup()}]Usage:[/] [{Palette.Id.ToMarkup()}]{Markup.Escape(path)}[/]",
        };
        if (VisibleOptions(command).Any())
        {
            parts.Add($"[{Palette.Option.ToMarkup()}][[OPTIONS]][/]");
        }

        parts.AddRange(command.Arguments.Select(a => $"[{Palette.Metavar.ToMarkup()}]{Markup.Escape(ArgumentName(a))}[/]"));

        // Groups always advertise COMMAND, even when every subcommand is hidden (Typer does too).
        if (command.Subcommands.Count > 0)
        {
            parts.Add($"[{Palette.Id.ToMarkup()}]COMMAND[/] [{Palette.Metavar.ToMarkup()}][[ARGS]]...[/]");
        }

        return string.Join(' ', parts);
    }

    internal static IEnumerable<string> CommandPath(Command command)
    {
        var names = new Stack<string>();
        Symbol? current = command;
        while (current is Command c)
        {
            names.Push(c is RootCommand ? CliApp.ProgramName : c.Name);
            current = c.Parents.FirstOrDefault();
        }

        return names;
    }

    /// <summary>Own options plus recursive options from ancestors (e.g. <c>--help</c>).</summary>
    internal static IEnumerable<Option> VisibleOptions(Command command)
    {
        var inherited = command.Parents.OfType<Command>()
            .SelectMany(Ancestors)
            .SelectMany(c => c.Options)
            .Where(o => o.Recursive);
        var all = command.Options.Concat(inherited).Where(o => !o.Hidden).Distinct().ToList();
        var help = all.OfType<System.CommandLine.Help.HelpOption>().ToList();
        var rest = all.Where(o => o is not System.CommandLine.Help.HelpOption).ToList();

        // Typer lists --help last on subcommands; the root callback puts it first.
        return command is RootCommand ? help.Concat(rest) : rest.Concat(help);
    }

    private static IEnumerable<Command> Ancestors(Command command)
    {
        Symbol? current = command;
        while (current is Command c)
        {
            yield return c;
            current = c.Parents.FirstOrDefault();
        }
    }

    internal static IEnumerable<Command> VisibleSubcommands(Command command) => command.Subcommands.Where(c => !c.Hidden);

    private static string PanelOf(Command command) => Panels.TryGetValue(command, out var panel) ? panel : DefaultPanel;

    /// <summary>Upper-case name in usage lines and errors, like Click.</summary>
    internal static string ArgumentName(Argument argument) => argument.Name.ToUpperInvariant();

    /// <summary>Positional arguments (all required in this CLI).</summary>
    private static Panel ArgumentsPanel(IEnumerable<Argument> arguments)
    {
        var grid = new Grid();
        grid.AddColumn(new GridColumn().NoWrap().PadLeft(0).PadRight(4));
        grid.AddColumn(new GridColumn().NoWrap().PadLeft(0).PadRight(6));
        grid.AddColumn(new GridColumn().NoWrap().PadLeft(0).PadRight(2));
        grid.AddColumn(new GridColumn().PadLeft(0).PadRight(0));
        foreach (var argument in arguments)
        {
            grid.AddRow(
                new Markup($"[{Palette.Error.ToMarkup()}]*[/]"),
                new Markup($"[{Palette.Option.ToMarkup()}]{Markup.Escape(argument.Name)}[/]"),
                new Markup($"[{Palette.Metavar.ToMarkup()}]TEXT[/]"),
                new Markup($"{HelpProse.ToMarkup(argument.Description ?? string.Empty)} [{Palette.RequiredLong.ToMarkup()}][[required]][/]"));
        }

        return Boxed(grid, "Arguments", Palette.Dim);
    }

    private static Panel OptionsPanel(IReadOnlyList<Option> options)
    {
        // Columns: [* required marker] long, alias, metavar, description (two-space gaps).
        var anyRequired = options.Any(o => o.Required);
        var grid = new Grid();
        if (anyRequired)
        {
            grid.AddColumn(new GridColumn().NoWrap().PadLeft(0).PadRight(1));
        }

        grid.AddColumn(new GridColumn().NoWrap().PadLeft(0).PadRight(2));

        // Typer keeps an (empty here) secondary-option column after the alias: four extra spaces.
        grid.AddColumn(new GridColumn().NoWrap().PadLeft(0).PadRight(6));
        grid.AddColumn(new GridColumn().NoWrap().PadLeft(0).PadRight(2));
        grid.AddColumn(new GridColumn().PadLeft(0).PadRight(0));
        foreach (var option in options)
        {
            var shortAlias = option.Aliases.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) ?? string.Empty;
            var description = HelpProse.ToMarkup(option.Description ?? string.Empty);
            if (Defaults.TryGetValue(option, out var shown))
            {
                description += $" [{Palette.Dim.ToMarkup()}][[default: {Markup.Escape(shown)}]][/]";
            }

            if (option.Required)
            {
                description += $" [{Palette.RequiredLong.ToMarkup()}][[required]][/]";
            }

            var cells = new List<Markup>();
            if (anyRequired)
            {
                cells.Add(new Markup(option.Required ? $"[{Palette.Error.ToMarkup()}]*[/]" : " "));
            }

            cells.Add(new Markup($"[{Palette.Option.ToMarkup()}]{Markup.Escape(option.Name)}[/]"));
            cells.Add(new Markup($"[{Palette.OptionAlias.ToMarkup()}]{Markup.Escape(shortAlias)}[/]"));
            cells.Add(new Markup($"[{Palette.Metavar.ToMarkup()}]{Markup.Escape(Metavar(option))}[/]"));
            cells.Add(new Markup(description));
            grid.AddRow([.. cells]);
        }

        return Boxed(grid, "Options", Palette.Dim);
    }

    private static Panel CommandsPanel(string name, IReadOnlyList<Command> commands)
    {
        var grid = new Grid();
        grid.AddColumn(new GridColumn().NoWrap().PadLeft(0).PadRight(2));
        grid.AddColumn(new GridColumn().PadLeft(0).PadRight(0));
        foreach (var command in commands)
        {
            grid.AddRow(
                new Markup($"[{Palette.Id.ToMarkup()}]{Markup.Escape(command.Name)}[/]"),
                new Markup(HelpProse.ToMarkup(ShortHelp.TryGetValue(command, out var text) ? text : command.Description ?? string.Empty)));
        }

        return Boxed(grid, name, name == FabricPanel ? Palette.PanelFabric : Palette.Dim);
    }

    private static Panel Boxed(Grid grid, string title, Style border) => new(grid)
    {
        Border = BoxBorder.Rounded,
        BorderStyle = border,
        Header = new PanelHeader($"[{border.ToMarkup()}] {Markup.Escape(title)} [/]", Justify.Left),
        Expand = true,
    };

    /// <summary>Click-style metavar: <c>TEXT</c>, <c>INTEGER</c>; empty for flags.</summary>
    internal static string Metavar(Option option)
    {
        if (option.Arity.MaximumNumberOfValues == 0 || option.ValueType == typeof(bool))
        {
            return string.Empty;
        }

        if (!string.IsNullOrEmpty(option.HelpName))
        {
            return option.HelpName;
        }

        var type = Nullable.GetUnderlyingType(option.ValueType) ?? option.ValueType;
        if (type.IsArray)
        {
            type = type.GetElementType()!;
        }
        else if (type.IsGenericType && type.GetGenericArguments() is [var element])
        {
            type = element;
        }

        return type == typeof(int) || type == typeof(long) ? "INTEGER"
            : type == typeof(double) || type == typeof(float) ? "FLOAT"
            : type == typeof(bool) ? "BOOLEAN"
            : type.IsEnum ? "[" + string.Join('|', Enum.GetNames(type)).ToLowerInvariant() + "]"
            : "TEXT";
    }
}
