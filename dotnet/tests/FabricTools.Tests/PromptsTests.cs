using FabricTools.Ui;

namespace FabricTools.Tests;

[Collection(SerialConsoleTests.Name)]
public class PromptsTests
{
    [Theory]
    [InlineData("y\n", true)]
    [InlineData("YES\n", true)]
    [InlineData(" n \n", false)]
    [InlineData("no\n", false)]
    [InlineData("\n", false)]
    public void Confirm_ParsesAnswers(string input, bool expected)
    {
        using var scope = new ConsoleScope(input);
        Assert.Equal(expected, Prompts.Confirm("Overwrite?"));
        Assert.StartsWith("Overwrite? [y/N]: ", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Confirm_EmptyUsesDefaultTrue()
    {
        using var scope = new ConsoleScope("\n");
        Assert.True(Prompts.Confirm("Go?", defaultValue: true));
        Assert.StartsWith("Go? [Y/n]: ", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Confirm_LongMessageIsNotWrapped()
    {
        var message = "About to overwrite " + string.Join(' ', Enumerable.Repeat("word", 40)) + " --include-schedules / -i";
        using var scope = new ConsoleScope("n\n");
        Assert.False(Prompts.Confirm(message));
        Assert.StartsWith($"{message} [y/N]: ", Ui.Echo.StripAnsi(scope.Out.Output), StringComparison.Ordinal);
    }

    [Fact]
    public void EchoLine_UsesWriterNewlineForEmbeddedBreaks()
    {
        using var scope = new ConsoleScope();
        var writer = new StringWriter { NewLine = "\r\n" };
        Consoles.Out = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings
        {
            Ansi = Spectre.Console.AnsiSupport.No,
            Out = new Spectre.Console.AnsiConsoleOutput(writer),
        });
        Echo.Line("--- a\n+++ b\r\n@@ x");
        Assert.Equal("--- a\r\n+++ b\r\n@@ x\r\n", writer.ToString());
    }

    [Fact]
    public void Confirm_InvalidInputAsksAgain()
    {
        using var scope = new ConsoleScope("maybe\ny\n");
        Assert.True(Prompts.Confirm("Go?"));
        Assert.Contains("Error: invalid input", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Confirm_EofReturnsFalseAndFinishesLine()
    {
        using var scope = new ConsoleScope(string.Empty);
        Assert.False(Prompts.Confirm("Go?"));
        Assert.EndsWith("Go? [y/N]: \n", scope.Out.Output.Replace("\r", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void Confirm_ErrWritesPromptToStderr()
    {
        using var scope = new ConsoleScope("y\n");
        Assert.True(Prompts.Confirm("Go?", err: true));
        Assert.Contains("Go? [y/N]: ", scope.Err.Output, StringComparison.Ordinal);
        Assert.Equal(string.Empty, scope.Out.Output);
    }

    [Fact]
    public void ConfirmOrAbort_SilentSkipsPrompt()
    {
        using var scope = new ConsoleScope(string.Empty);
        Prompts.ConfirmOrAbort("Go?", silent: true);
        Assert.Equal(string.Empty, scope.Out.Output);
    }

    [Theory]
    [InlineData("n\n")]
    [InlineData("")]
    public void ConfirmOrAbort_DeclineOrInterruptThrows(string input)
    {
        using var scope = new ConsoleScope(input);
        var exc = Assert.Throws<ConfirmationAbortedException>(() => Prompts.ConfirmOrAbort("Go?", silent: false));
        Assert.Equal(Panels.AbortMessage, exc.Message);
    }
}
