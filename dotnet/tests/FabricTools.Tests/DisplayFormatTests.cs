using FabricTools.Display;

namespace FabricTools.Tests;

public class DisplayFormatTests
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
        Assert.Equal(expected, DisplayFormat.ResolveGuidLength(Env(raw)));
    }

    [Fact]
    public void FormatGuid_ShortensToDefaultPrefix()
    {
        Assert.Equal("a1b2c3d", DisplayFormat.FormatGuid(Guid, getEnv: Env(null)));
    }

    [Fact]
    public void FormatGuid_ExplicitLength()
    {
        Assert.Equal("a1b2", DisplayFormat.FormatGuid(Guid, length: 4));
        Assert.Equal(Guid, DisplayFormat.FormatGuid(Guid, length: 36));
    }

    [Fact]
    public void FormatGuid_FullKeepsWholeGuid()
    {
        Assert.Equal(Guid, DisplayFormat.FormatGuid(Guid, getEnv: Env("full")));
    }

    [Fact]
    public void FormatGuid_NonGuidPassesThrough()
    {
        Assert.Equal(" Sales ", DisplayFormat.FormatGuid(" Sales "));
    }

    [Fact]
    public void IsGuid_TrimsAndIgnoresCase()
    {
        Assert.True(DisplayFormat.IsGuid("  " + Guid.ToUpperInvariant() + " "));
        Assert.False(DisplayFormat.IsGuid("a1b2c3d4"));
    }

    [Theory]
    [InlineData("Sales", Guid, "Sales (a1b2c3d)")]
    [InlineData(" Sales ", Guid, "Sales (a1b2c3d)")]
    [InlineData(null, Guid, "a1b2c3d")]
    [InlineData("", Guid, "a1b2c3d")]
    [InlineData(Guid, Guid, "a1b2c3d")]
    [InlineData("Sales", null, "Sales")]
    [InlineData(null, null, "-")]
    public void FormatItemRef_NameAndShortId(string? name, string? id, string expected)
    {
        Assert.Equal(expected, DisplayFormat.FormatItemRef(name, id, Env(null)));
    }

    [Fact]
    public void FormatLocalPath_RelativeUnderCwd()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "ft-cwd");
        Assert.Equal(Path.Combine("temp", "x.ipynb"), DisplayFormat.FormatLocalPath(Path.Combine(cwd, "temp", "x.ipynb"), cwd));
        Assert.Equal(".", DisplayFormat.FormatLocalPath(cwd, cwd));
    }

    [Fact]
    public void FormatLocalPath_OutsideCwdStaysAbsolute()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "ft-cwd");
        var outside = Path.Combine(Path.GetTempPath(), "ft-cwd-other", "x.ipynb");
        Assert.Equal(Path.GetFullPath(outside), DisplayFormat.FormatLocalPath(outside, cwd));
    }
}
