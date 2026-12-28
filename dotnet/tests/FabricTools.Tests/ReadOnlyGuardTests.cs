using FabricTools.Sync;

namespace FabricTools.Tests;

public class ReadOnlyGuardTests
{
    private static Func<string, string?> Env(string? value) => _ => value;

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("YES", true)]
    [InlineData("on", true)]
    [InlineData(" on ", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsEnabled_TruthyValues(string? value, bool expected)
    {
        Assert.Equal(expected, ReadOnlyGuard.IsEnabled(Env(value)));
    }

    [Theory]
    [InlineData(CommandMode.Download)]
    [InlineData(CommandMode.Compare)]
    public void EnsureCommandAllowed_AllowsReadModes(CommandMode mode)
    {
        ReadOnlyGuard.EnsureCommandAllowed(mode, dryRun: false, Env("1"));
    }

    [Theory]
    [InlineData(CommandMode.Deploy)]
    [InlineData(CommandMode.Delete)]
    public void EnsureCommandAllowed_AllowsMutatingDryRun(CommandMode mode)
    {
        ReadOnlyGuard.EnsureCommandAllowed(mode, dryRun: true, Env("1"));
    }

    [Theory]
    [InlineData(CommandMode.Deploy, "deploy")]
    [InlineData(CommandMode.Delete, "delete")]
    public void EnsureCommandAllowed_RefusesMutatingExecute(CommandMode mode, string word)
    {
        var exc = Assert.Throws<ReadOnlyException>(() => ReadOnlyGuard.EnsureCommandAllowed(mode, dryRun: false, Env("1")));
        Assert.Equal(
            $"Refusing {word}: FABRIC_TOOLS_READONLY is set. Unset it, or use --dry-run to validate without changes.",
            exc.Message);
    }

    [Fact]
    public void EnsureCommandAllowed_OffAllowsEverything()
    {
        ReadOnlyGuard.EnsureCommandAllowed(CommandMode.Deploy, dryRun: false, Env(null));
    }

    [Fact]
    public void EnsureMutationAllowed_RefusesNamedAction()
    {
        var exc = Assert.Throws<ReadOnlyException>(() => ReadOnlyGuard.EnsureMutationAllowed("role member add", dryRun: false, Env("1")));
        Assert.StartsWith("Refusing role member add: FABRIC_TOOLS_READONLY is set.", exc.Message, StringComparison.Ordinal);
        ReadOnlyGuard.EnsureMutationAllowed("role member add", dryRun: true, Env("1"));
    }

    [Fact]
    public void EnsureSetupMutationAllowed_RefusesSetup()
    {
        var exc = Assert.Throws<ReadOnlyException>(() => ReadOnlyGuard.EnsureSetupMutationAllowed("install", Env("1")));
        Assert.Contains("Refusing setup install", exc.Message, StringComparison.Ordinal);
        Assert.Contains("(setup status and setup update --check remain allowed)", exc.Message, StringComparison.Ordinal);
    }
}
