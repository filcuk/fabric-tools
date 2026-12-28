using FabricTools.Cli;
using FabricTools.Parsing;

namespace FabricTools.Tests;

public class DisabledOptionsTests
{
    private const string Item = "11111111-1111-1111-1111-111111111111:22222222-2222-2222-2222-222222222222";

    private static string[] Strip(params string[] argv) =>
        DisabledOptions.Strip(CliApp.Build(), EndpointParser.RejoinSpacedCsvArgv(argv));

    [Theory]
    [InlineData("-/t", Item)]
    [InlineData("--/target", Item)]
    [InlineData("--/target=" + Item)]
    [InlineData("-/t=" + Item)]
    public void ValueOption_DropsFlagAndValue(params string[] disabled)
    {
        Assert.Equal(["notebook", "delete", "-s"], Strip(["notebook", "delete", .. disabled, "-s"]));
    }

    [Theory]
    [InlineData("-/d")]
    [InlineData("--/dry-run")]
    public void Flag_DropsOnlyItself(string disabled)
    {
        Assert.Equal(["notebook", "delete", "-t", Item], Strip("notebook", "delete", disabled, "-t", Item));
    }

    [Fact]
    public void SpacedCsvValue_IsDroppedWhole()
    {
        Assert.Equal(["notebook", "delete", "-s"], Strip("notebook", "delete", "-/t", "a,", "b,", "c", "-s"));
    }

    [Fact]
    public void AfterDoubleDash_IsKept()
    {
        Assert.Equal(["notebook", "delete", "--", "-/t", "x"], Strip("notebook", "delete", "--", "-/t", "x"));
    }

    [Fact]
    public void UnknownName_IsKept()
    {
        Assert.Equal(["notebook", "delete", "-/zz", "x"], Strip("notebook", "delete", "-/zz", "x"));
    }

    [Fact]
    public void RootOption_IsFoundFromSubcommand()
    {
        Assert.Equal(["notebook", "delete"], Strip("notebook", "delete", "--/interactive"));
    }

    [Fact]
    public void Invoke_IgnoresDisabledFlag()
    {
        var output = new StringWriter();
        Assert.Equal(ExitCodes.Ok, CliApp.Invoke(["-/i", "--version"], output, output));
        Assert.Equal($"fabric-tools {CliApp.Version}", output.ToString().Trim());
    }

    [Fact]
    public void Invoke_UnknownDisabledName_IsUsageError()
    {
        var output = new StringWriter();
        Assert.Equal(CliApp.UsageErrorCode, CliApp.Invoke(["notebook", "delete", "-/zz"], output, output));
        Assert.Contains("No such option: -/zz", output.ToString(), StringComparison.Ordinal);
    }
}
