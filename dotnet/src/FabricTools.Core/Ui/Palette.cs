using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>
/// CLI colour roles (see DESIGN.md). Mirrors <c>fabric_tools.colours</c>.
/// </summary>
/// <remarks>
/// Rich's ANSI names map to Spectre's xterm names by palette index, so terminal themes
/// still apply: Rich <c>red</c> = ANSI 1 = Spectre <see cref="Color.Maroon"/>,
/// <c>bright_yellow</c> = ANSI 11 = <see cref="Color.Yellow"/>, and so on.
/// </remarks>
public static class Palette
{
    public static readonly Style Error = new(Color.Maroon);
    public static readonly Style Warn = new(Color.Olive);
    public static readonly Style Metavar = new(Color.Yellow);
    public static readonly Style Ok = new(Color.Green);
    public static readonly Style Id = new(Color.Teal);
    public static readonly Style Option = new(Color.Purple);

    /// <summary>Truecolor so aliases stay distinct where ANSI bright magenta equals magenta.</summary>
    public static readonly Style OptionAlias = new(new Color(0xff, 0x9c, 0xf5));

    public static readonly Style Dim = new(decoration: Decoration.Dim);
    public static readonly Style Header = new(Color.Navy);
    public static readonly Style Info = new(Color.Blue);
    public static readonly Style RequiredLong = new(Color.Maroon, decoration: Decoration.Dim);

    /// <summary>Fabric teal (<c>#8acfb3</c>): root help Fabric panel, banner FABRIC.</summary>
    public static readonly Style PanelFabric = new(new Color(0x8a, 0xcf, 0xb3));

    public static readonly Style BannerFabric = PanelFabric;
    public static readonly Style BannerSep = new(new Color(0x1d, 0x8e, 0x7a));
    public static readonly Style BannerTools = BannerSep;

    /// <summary>Activity spinner glyph (text stays primary).</summary>
    public static readonly Style Spinner = Ok;

    /// <summary>One swatch row for <c>debug color</c>.</summary>
    public sealed record Row(string Name, Style? Style, string Usage);

    public static readonly IReadOnlyList<Row> Rows =
    [
        new("red", Error, "Error / failure; help required marker *"),
        new("dim red", RequiredLong, "Help required marker [required]"),
        new("yellow", Warn, "Warning / cancel / soft fail"),
        new("bright yellow", Metavar, "Help metavar column / <placeholders>; Power BI; optional [metavar] prose"),
        new("green", Ok, "Success / affirmative; Success panel"),
        new("cyan", Id, "Identifier / command hint; Usage command path / COMMAND; created GUIDs; usage-error command names"),
        new("magenta", Option, "Command option — long (help, panels); [OPTIONS]"),
        new("bright magenta", OptionAlias, "Command option — alias (help, panels)"),
        new("dim", Dim, "Muted hint; secondary columns / keys; root help subtitle; Usage: label"),
        new("blue", Header, "Table header"),
        new("bright blue", Info, "Info / tip panel"),
        new("teal", PanelFabric, "Root help — Fabric panel; banner FABRIC; Fabric in help"),
        new("#1d8e7a", BannerTools, "Root help — banner - / TOOLS"),
        new("default", null, "Primary text"),
    ];

    /// <summary>Style for an <c>env list</c> status token.</summary>
    public static Style EnvStatusStyle(string status) => status switch
    {
        "enabled" or "set" => Ok,
        "set (not enabled)" => Warn,
        _ => Dim,
    };

    /// <summary>Style for a run / refresh status token (<c>status</c>, <c>history</c>); active and unknown ones stay primary.</summary>
    public static Style? JobStatusStyle(string status) => status switch
    {
        "Completed" => Ok,
        "Failed" or "TimedOut" => Error,
        "Cancelled" or "Canceled" or "Deduped" or "Disabled" => Warn,
        "never run" => Dim,
        _ => (Style?)null,
    };
}
