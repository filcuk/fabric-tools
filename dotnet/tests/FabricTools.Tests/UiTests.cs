using FabricTools.Ui;
using Spectre.Console;
using Spectre.Console.Testing;

namespace FabricTools.Tests;

public class UiTests
{
    [Fact]
    public void StatusDetail_FormatsModuleActionNameDetail()
    {
        Assert.Equal("notebook: downloading…", ActivityStatus.StatusDetail("notebook", "downloading"));
        Assert.Equal(
            "pipeline: running (Sales) · 3/12 Copy1…",
            ActivityStatus.StatusDetail("pipeline", "running", "Sales", "3/12 Copy1"));
    }

    [Fact]
    public void StatusDetail_ShortensGuidAndLongNames()
    {
        var label = ActivityStatus.FormatLabel(new string('x', 60));
        Assert.Equal(48, label.Length);
        Assert.EndsWith("…", label, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgressMessage_PrefixesStep()
    {
        Assert.Equal("1 of 3 · detail", ActivityStatus.ProgressMessage(1, 3, "detail"));
    }

    [Fact]
    public void Banner_PrintsFourLinesAndSubtitle()
    {
        var console = new TestConsole();
        Banner.Print("Subtitle here", console);
        var lines = console.Lines;
        Assert.Equal(Banner.Lines, lines.Take(4));
        Assert.Equal("Subtitle here", lines[4].TrimEnd());
    }

    [Fact]
    public void ColorSwatch_RightAlignsNames()
    {
        var console = new TestConsole();
        console.Profile.Width = 200;
        Banner.PrintColorSwatch(console);
        var width = Palette.Rows.Max(r => r.Name.Length);
        Assert.Equal(Palette.Rows.Count, console.Lines.Count);
        Assert.StartsWith(new string(' ', width - 3) + "red  Error", console.Lines[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Use --target here.", "--target", "purple")]
    [InlineData("Use -t here.", "-t", "#FF9CF5")]
    [InlineData("Pass <path> now.", "<path>", "yellow")]
    [InlineData("Run fabric-tools setup update now.", "fabric-tools setup update", "teal")]
    public void Prose_HighlightsTokens(string message, string token, string colour)
    {
        var markup = Prose.Highlight(message);
        Assert.Contains($"[{colour}]{Markup.Escape(token)}[/]", markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Prose_DoesNotColourOptionInsideWords()
    {
        Assert.Equal("dry-run and fabric-tools is", Prose.Highlight("dry-run and fabric-tools is")
            .Replace("[teal]fabric-tools[/]", "fabric-tools", StringComparison.Ordinal));
    }

    [Fact]
    public void Panel_UsesDefaultForBlankBody()
    {
        var console = new TestConsole();
        console.Write(Panels.Build("  ", Palette.Error, "Error", "Operation failed."));
        Assert.Contains("Error", console.Output, StringComparison.Ordinal);
        Assert.Contains("Operation failed.", console.Output, StringComparison.Ordinal);
    }
}
