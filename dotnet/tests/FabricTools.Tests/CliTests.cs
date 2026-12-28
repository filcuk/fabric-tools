using System.CommandLine;
using FabricTools.Cli;

namespace FabricTools.Tests;

public class CliTests
{
    private static (int Code, string Output) Invoke(params string[] args)
    {
        var output = new StringWriter();
        var code = CliApp.Invoke(args, output, output);
        // Spectre colours a StringWriter when TERM advertises colour; assert on plain text.
        return (code, System.Text.RegularExpressions.Regex.Replace(output.ToString(), "\u001b\\[[0-9;?]*[A-Za-z]", string.Empty));
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    public void Version_PrintsProgramAndVersion(string flag)
    {
        var (code, output) = Invoke(flag);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal($"fabric-tools {CliApp.Version}", output.Trim());
    }

    [Fact]
    public void Version_HasNoBuildMetadata()
    {
        Assert.DoesNotContain('+', CliApp.Version);
        Assert.Matches(@"^\d+\.\d+\.\d+", CliApp.Version);
    }

    [Fact]
    public void Debug_IsHiddenWithExpectedSubcommands()
    {
        var debug = CliApp.Build().Subcommands.Single(c => c.Name == "debug");
        Assert.True(debug.Hidden);
        Assert.Equal(["color", "banner", "spinner", "auth"], debug.Subcommands.Select(c => c.Name));
    }

    [Fact]
    public void UnknownCommand_PrintsUsageAndErrorPanel()
    {
        var (code, output) = Invoke("nope");
        Assert.Equal(CliApp.UsageErrorCode, code);
        Assert.StartsWith("Usage: fabric-tools [OPTIONS] COMMAND [ARGS]...", output, StringComparison.Ordinal);
        Assert.Contains("No such command nope.", output, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownOption_IsReportedAsNoSuchOption()
    {
        var (code, output) = Invoke("--nope");
        Assert.Equal(CliApp.UsageErrorCode, code);
        Assert.Contains("No such option: --nope", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RootWithoutArgs_PrintsBannerAndHelp()
    {
        var (code, output) = Invoke();
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("|__|  |__,|", output, StringComparison.Ordinal);
        Assert.Contains("Usage: fabric-tools [OPTIONS]", output, StringComparison.Ordinal);
        Assert.Contains("--version", output, StringComparison.Ordinal);
        Assert.DoesNotContain("debug", output, StringComparison.Ordinal);
    }

    [Fact]
    public void BareGroup_PrintsHelpAndExitsTwo()
    {
        var (code, output) = Invoke("debug");
        Assert.Equal(CliApp.UsageErrorCode, code);
        Assert.Contains("Internal debug helpers.", output, StringComparison.Ordinal);
        Assert.Contains("Usage: fabric-tools debug [OPTIONS] COMMAND [ARGS]...", output, StringComparison.Ordinal);
        Assert.Contains("spinner", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void Help_AcceptsOnlyLongAndH(string flag)
    {
        var (code, output) = Invoke("debug", flag);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Show this message and exit.", output, StringComparison.Ordinal);
        Assert.Equal(CliApp.UsageErrorCode, Invoke("debug", "-?").Code);
    }
}
