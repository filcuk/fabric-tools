using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>ASCII banner (root help, interactive mode) and the <c>debug color</c> swatch.</summary>
public static class Banner
{
    public const string Subtitle = "CLI for working with Microsoft Fabric artifacts.";

    // Column splits: FABRIC | "-" gap | TOOLS.
    private const int FabricEnd = 25;
    private const int ToolsStart = 30;

    internal static readonly string[] Lines =
    [
        " _____     _       _      _____         _     ",
        "|   __|___| |_ ___|_|___ |_   _|___ ___| |___ ",
        "|   __| .'| . |  _| |  _|  | | | . | . | |_ -|",
        "|__|  |__,|___|_| |_|___|  |_| |___|___|_|___|",
    ];

    /// <summary>Print the banner (stdout) with FABRIC / - / TOOLS colours, then an optional dim subtitle.</summary>
    public static void Print(string? subtitle = null, IAnsiConsole? console = null)
    {
        console ??= Consoles.Out;
        foreach (var raw in Lines)
        {
            console.Write(new Text(raw[..FabricEnd], Palette.BannerFabric));
            console.Write(new Text(raw[FabricEnd..ToolsStart], Palette.BannerSep));
            console.Write(new Text(raw[ToolsStart..], Palette.BannerTools));
            console.WriteLine();
        }

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            console.Write(new Text(subtitle.Trim(), Palette.Dim));
            console.WriteLine();
        }
    }

    /// <summary>Two-column palette demo (<c>debug color</c>): right-aligned name, usage.</summary>
    public static void PrintColorSwatch(IAnsiConsole? console = null)
    {
        console ??= Consoles.Out;
        var width = Palette.Rows.Max(r => r.Name.Length);
        foreach (var row in Palette.Rows)
        {
            console.Write(new Text(row.Name.PadLeft(width), row.Style ?? Style.Plain));
            console.Write(new Text("  " + row.Usage));
            console.WriteLine();
        }
    }
}
