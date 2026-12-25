using System.Globalization;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Kinds.Notebook;

namespace FabricTools.Tests;

/// <summary><c>difflib</c> and nbdime ports against Python-generated fixtures.</summary>
public class DiffTests
{
    private static string Opcodes(IEnumerable<Opcode> ops) =>
        string.Join(';', ops.Select(o => string.Create(CultureInfo.InvariantCulture, $"{o.Tag},{o.I1},{o.I2},{o.J1},{o.J2}")));

    private static string Opcodes(JsonNode? node) =>
        string.Join(';', node!.AsArray().Select(o =>
        {
            var a = o!.AsArray();
            return string.Create(CultureInfo.InvariantCulture, $"{a[0]!.GetValue<string>()},{a[1]},{a[2]},{a[3]},{a[4]}");
        }));

    [Fact]
    public void SequenceMatcher_MatchesPythonDifflib()
    {
        var failures = new List<string>();
        var n = 0;
        foreach (var node in Golden.LoadArray("difflib/cases.json"))
        {
            var c = node!.AsObject();
            n++;
            if (c["kind"]!.GetValue<string>() == "chars")
            {
                var (a, b) = (c["a"]!.GetValue<string>(), c["b"]!.GetValue<string>());
                foreach (var autojunk in new[] { false, true })
                {
                    var expected = c[autojunk ? "autojunkTrue" : "autojunkFalse"]!;
                    var m = PyDifflib.ForStrings(a, b, autojunk);
                    Check($"chars {n} autojunk={autojunk} opcodes", Opcodes(expected["opcodes"]), Opcodes(m.GetOpcodes()));
                    Check($"chars {n} ratio", expected["ratio"]!.GetValue<double>(), m.Ratio());
                    Check($"chars {n} quick", expected["quickRatio"]!.GetValue<double>(), m.QuickRatio());
                    Check($"chars {n} realQuick", expected["realQuickRatio"]!.GetValue<double>(), m.RealQuickRatio());
                }
            }
            else
            {
                var a = Golden.Strings(c["a"])!;
                var b = Golden.Strings(c["b"])!;
                var m = new SequenceMatcher<string>(a, b, comparer: StringComparer.Ordinal);
                Check($"lines {n} opcodes", Opcodes(c["opcodes"]), Opcodes(m.GetOpcodes()));
                Check($"lines {n} ratio", c["ratio"]!.GetValue<double>(), m.Ratio());
                Check(
                    $"lines {n} grouped",
                    string.Join('|', c["grouped1"]!.AsArray().Select(Opcodes)),
                    string.Join('|', m.GetGroupedOpcodes(1).Select(g => Opcodes(g))));
                Check($"lines {n} unified", c["unified"]!.GetValue<string>(), string.Concat(PyDifflib.UnifiedDiff(a, b, "remote/x", "local/x")));
                var bareA = a.Select(x => x.TrimEnd('\n')).ToList();
                var bareB = b.Select(x => x.TrimEnd('\n')).ToList();
                Check($"lines {n} unified bare", c["unifiedN1Bare"]!.GetValue<string>(), string.Join('\n', PyDifflib.UnifiedDiff(bareA, bareB, n: 1, lineterm: string.Empty)));
            }
        }

        Assert.True(n >= 60, $"only {n} difflib cases loaded");
        Assert.True(failures.Count == 0, string.Join('\n', failures.Take(10)));

        void Check<T>(string what, T expected, T actual)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                failures.Add($"{what}\n  expected: {expected}\n  actual:   {actual}");
            }
        }
    }

    [Fact]
    public void NotebookDiff_MatchesNbdime()
    {
        using var tmp = new TempDir();
        var failures = new List<string>();
        var cases = Golden.LoadArray("notebook/diff_cases.json");
        Assert.True(cases.Count >= 50, $"only {cases.Count} notebook cases loaded");
        foreach (var node in cases)
        {
            var c = node!.AsObject();
            var name = c["name"]!.GetValue<string>();
            var left = NotebookDiff.LoadForDiff(tmp.Write("left.ipynb", c["left"]!.ToJsonString()));
            var right = NotebookDiff.LoadForDiff(tmp.Write("right.ipynb", c["right"]!.ToJsonString()));
            var diff = NotebookDiff.DiffNotebooks(left, right, c["ignoreOutputs"]!.GetValue<bool>());
            var text = NotebookDiff.PrettyPrint("remote:remote.ipynb", "local:nb.ipynb", left, diff);
            var expected = c["diffText"]!.GetValue<string>();
            if (c["identical"]!.GetValue<bool>() != (diff.Count == 0) || text != expected)
            {
                failures.Add($"{name}\n--- expected\n{Visible(expected)}\n--- actual\n{Visible(text)}");
            }
        }

        Assert.True(failures.Count == 0, $"{failures.Count} case(s) differ:\n" + string.Join("\n\n", failures.Take(4)));
    }

    [Theory]
    [InlineData("a\nb\r\nc\rd\ve\ff\u001cg\u0085h{LS}i{PS}j", 10)]
    [InlineData("a\n", 1)]
    [InlineData("", 0)]
    [InlineData("\n\n", 2)]
    public void SplitLines_MatchesPython(string text, int count)
    {
        text = text.Replace("{LS}", char.ConvertFromUtf32(0x2028), StringComparison.Ordinal)
            .Replace("{PS}", char.ConvertFromUtf32(0x2029), StringComparison.Ordinal);
        Assert.Equal(count, PyText.SplitLines(text).Count);
        Assert.Equal(text, string.Concat(PyText.SplitLines(text, keepEnds: true)));
    }

    [Fact]
    public void PyValue_FollowsPythonEquality()
    {
        Assert.True(PyValue.Equal(JsonNode.Parse("1"), JsonNode.Parse("1.0")));
        Assert.True(PyValue.Equal(JsonNode.Parse("true"), JsonNode.Parse("1")));
        Assert.False(PyValue.Equal(JsonNode.Parse("\"1\""), JsonNode.Parse("1")));
        Assert.True(PyValue.Equal(JsonNode.Parse("""{"a":[1,{"b":null}]}"""), JsonNode.Parse("""{"a":[1.0,{"b":null}]}""")));
        Assert.Equal("{'a': [1, 2.5, True, None], 'b': 'x'}", PyValue.Repr(JsonNode.Parse("""{"b":"x","a":[1,2.5,true,null]}""")));
    }

    private static string Visible(string text) => text.Replace("\u001b", "\\e", StringComparison.Ordinal);
}
