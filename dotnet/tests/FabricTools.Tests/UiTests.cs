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
    public void Prose_StylesOptionsAliasesInvocationsAndPlaceholders()
    {
        var markup = Prose.Highlight("download requires a local --target path (-t). Run: fabric-tools setup update. See <workspaceId>.");
        Assert.Contains("[purple]--target[/]", markup, StringComparison.Ordinal);
        Assert.Contains("[#FF9CF5]-t[/]", markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[teal]fabric-tools setup update[/]", markup, StringComparison.Ordinal);
        Assert.Contains("[yellow]<workspaceId>[/]", markup, StringComparison.Ordinal);
        Assert.StartsWith("download requires", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Prose_SkipsGuidsPathsAndProse()
    {
        const string message = @"fabric-tools is not found; item 1b396529-da9c-453a-bb58-7b2ab95117e2 in temp\my-report -> done; non-TTY";
        var markup = Prose.Highlight(message);
        Assert.Equal(Markup.Escape(message).Replace("fabric-tools", "[teal]fabric-tools[/]", StringComparison.Ordinal), markup);
    }

    [Fact]
    public void UsageError_UnquotesAndColoursCommandSuggestion()
    {
        var markup = Prose.FormatUsageErrorMessage("No such command 'dowload'. Did you mean 'download'?");
        Assert.Equal("No such command dowload. Did you mean download?", Prose.StripMarkup(markup));
        Assert.Contains("[teal]dowload[/]", markup, StringComparison.Ordinal);
        Assert.Contains("[teal]download[/]", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void UsageError_UnquotesMultipleSuggestionsAndOptions()
    {
        var markup = Prose.FormatUsageErrorMessage("No such command 'depoly'. Did you mean 'deploy', 'delete'?");
        Assert.DoesNotContain('\'', Prose.StripMarkup(markup));
        Assert.Contains("[teal]deploy[/]", markup, StringComparison.Ordinal);
        Assert.Contains("[teal]delete[/]", markup, StringComparison.Ordinal);

        var missing = Prose.FormatUsageErrorMessage("Missing option '--role' / '-r'.");
        Assert.Equal("Missing option --role / -r.", Prose.StripMarkup(missing));
        Assert.Contains("[purple]--role[/]", missing, StringComparison.Ordinal);
        Assert.Contains("[#FF9CF5]-r[/]", missing, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UsageError_KeepsQuotedValues()
    {
        var markup = Prose.FormatUsageErrorMessage("Invalid value for '--target' / '-t': 'abc' is not valid.");
        Assert.Equal("Invalid value for --target / -t: 'abc' is not valid.", Prose.StripMarkup(markup));
    }

    [Fact]
    public void RenderAnsi_PlainWhenConsoleHasNoColour()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        Assert.Equal("Use --target now", Prose.RenderAnsi("Use --target now", console));
        Assert.Equal("Use --target now", Prose.RenderAnsi("Use --target now", new TestConsole().Colors(ColorSystem.NoColors)));
    }

    [Fact]
    public void RenderAnsi_EmitsAnsiOnColourConsole()
    {
        var console = new TestConsole().EmitAnsiSequences().Colors(ColorSystem.TrueColor);
        var text = Prose.RenderAnsi("Use --target now", console);
        Assert.Contains("\u001b[", text, StringComparison.Ordinal);
        Assert.Contains("--target", text, StringComparison.Ordinal);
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
