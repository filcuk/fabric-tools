using System.Text.Json.Nodes;
using FabricTools.Compat;

namespace FabricTools.Tests;

public class CompatTests
{
    [Theory]
    [InlineData("11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111")]
    [InlineData("{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")]
    [InlineData("urn:uuid:aaaaaaaabbbbccccddddeeeeeeeeeeee", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")]
    [InlineData("aaaa-aaaabbbbccccddddeeeeeeeeeeee", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")]
    public void PyUuid_AcceptsPythonForms(string input, string expected)
    {
        Assert.True(PyUuid.TryNormalize(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("11111111-1111-1111-1111-11111111111g")]
    [InlineData("11111111-1111-1111-1111-1111111111111")]
    public void PyUuid_Rejects(string input) => Assert.False(PyUuid.IsUuid(input));

    [Theory]
    [InlineData("abc", "'abc'")]
    [InlineData("it's", "\"it's\"")]
    [InlineData("both ' and \"", "'both \\' and \"'")]
    [InlineData("tab\tnew\nline\\", "'tab\\tnew\\nline\\\\'")]
    [InlineData("bell\u0007 nbsp\u00a0 ✓", "'bell\\x07 nbsp\\xa0 ✓'")]
    [InlineData("zw\u200b", "'zw\\u200b'")]
    public void PyRepr_MatchesPython(string input, string expected) => Assert.Equal(expected, PyRepr.Str(input));

    [Theory]
    [InlineData("./a/b.txt", "a/b.txt", "b.txt", ".txt")]
    [InlineData("a//b/", "a/b", "b", "")]
    [InlineData(".", ".", "", "")]
    [InlineData("", ".", "", "")]
    [InlineData("../x.tar.gz", "../x.tar.gz", "x.tar.gz", ".gz")]
    [InlineData(".ftdep", ".ftdep", ".ftdep", "")]
    [InlineData("name.", "name.", "name.", ".")]
    public void PyPath_Basics(string input, string posix, string name, string suffix)
    {
        Assert.Equal(posix, PyPath.AsPosix(input));
        Assert.Equal(name, PyPath.Name(input));
        Assert.Equal(suffix, PyPath.Suffix(input));
    }

    [Fact]
    public void PyPath_WindowsPrefixes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(@"C:\a\b", PyPath.Normalize("C:/a//b/"));
        Assert.Equal(@"C:\", PyPath.Normalize(@"C:\"));
        Assert.Equal(@"\\srv\share\x", PyPath.Normalize("//srv/share/x"));
        Assert.Equal(@"C:\a\y.txt", PyPath.WithName(@"C:\a\b", "y.txt"));
        Assert.Throws<ArgumentException>(() => PyPath.WithName(".", "x"));
    }

    [Fact]
    public void PyJson_MatchesPythonIndent2()
    {
        var node = new JsonObject
        {
            ["a"] = 1,
            ["s"] = "q\"\\\n\u0001é😀",
            ["n"] = null,
            ["t"] = true,
            ["e"] = new JsonArray(),
            ["o"] = new JsonObject(),
            ["l"] = new JsonArray(1, new JsonObject { ["k"] = "v" }),
        };
        const string expected = "{\n  \"a\": 1,\n  \"s\": \"q\\\"\\\\\\n\\u0001é😀\",\n  \"n\": null,\n  \"t\": true,\n  \"e\": [],\n  \"o\": {},\n  \"l\": [\n    1,\n    {\n      \"k\": \"v\"\n    }\n  ]\n}";
        Assert.Equal(expected, PyJson.Dumps(node));
    }
}
