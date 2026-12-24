using FabricTools.Ui;
using Spectre.Console;
using Spectre.Console.Testing;

namespace FabricTools.Tests;

public class PaletteTests
{
    private static string Ansi(Style style)
    {
        var console = new TestConsole().EmitAnsiSequences().Colors(ColorSystem.TrueColor);
        console.Write(new Text("x", style));
        return console.Output;
    }

    // Named roles must stay terminal-palette colours (theme-aware), not fixed RGB.
    [Theory]
    [InlineData("red", "1")]
    [InlineData("green", "2")]
    [InlineData("yellow", "3")]
    [InlineData("blue", "4")]
    [InlineData("magenta", "5")]
    [InlineData("cyan", "6")]
    [InlineData("bright yellow", "11")]
    [InlineData("bright blue", "12")]
    public void NamedRoles_UsePaletteIndex(string name, string index)
    {
        var row = Palette.Rows.First(r => r.Name == name);
        var ansi = Ansi(row.Style!.Value);
        var number = int.Parse(index, System.Globalization.CultureInfo.InvariantCulture);
        var fourBit = number < 8 ? $"\u001b[{30 + number}m" : $"\u001b[{90 + number - 8}m";
        Assert.True(
            ansi.Contains(fourBit, StringComparison.Ordinal) || ansi.Contains($"38;5;{index}m", StringComparison.Ordinal),
            $"{name}: {ansi.Replace("\u001b", "ESC", StringComparison.Ordinal)}");
    }

    [Fact]
    public void Truecolor_RolesEmitRgb()
    {
        Assert.Contains("38;2;138;207;179", Ansi(Palette.PanelFabric), StringComparison.Ordinal);
        Assert.Contains("38;2;255;156;245", Ansi(Palette.OptionAlias), StringComparison.Ordinal);
    }
}
