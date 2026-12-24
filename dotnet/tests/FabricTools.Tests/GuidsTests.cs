using FabricTools.Display;

namespace FabricTools.Tests;

public class GuidsTests
{
    private const string Guid = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";

    private static Func<string, string?> Env(string? value) => _ => value;

    [Theory]
    [InlineData(null, 7)]
    [InlineData("", 7)]
    [InlineData("12", 12)]
    [InlineData(" 3 ", 3)]
    [InlineData("full", null)]
    [InlineData("FULL", null)]
    [InlineData("0", null)]
    [InlineData("36", null)]
    [InlineData("37", 7)]
    [InlineData("-1", 7)]
    [InlineData("abc", 7)]
    public void ResolveGuidLength_FollowsEnvRules(string? raw, int? expected)
    {
        Assert.Equal(expected, Guids.ResolveGuidLength(Env(raw)));
    }

    [Fact]
    public void FormatGuid_ShortensToDefaultPrefix()
    {
        Assert.Equal("a1b2c3d", Guids.FormatGuid(Guid, getEnv: Env(null)));
    }

    [Fact]
    public void FormatGuid_FullKeepsWholeGuid()
    {
        Assert.Equal(Guid, Guids.FormatGuid(Guid, getEnv: Env("full")));
    }

    [Fact]
    public void FormatGuid_NonGuidPassesThrough()
    {
        Assert.Equal(" Sales ", Guids.FormatGuid(" Sales "));
    }

    [Fact]
    public void IsGuid_TrimsAndIgnoresCase()
    {
        Assert.True(Guids.IsGuid("  " + Guid.ToUpperInvariant() + " "));
        Assert.False(Guids.IsGuid("a1b2c3d4"));
    }
}
