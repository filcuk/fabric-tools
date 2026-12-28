using System.Globalization;
using System.Text;

namespace FabricTools.Compat;

/// <summary>One <c>difflib</c> opcode: <c>(tag, i1, i2, j1, j2)</c>.</summary>
public readonly record struct Opcode(string Tag, int I1, int I2, int J1, int J2);

/// <summary>One <c>difflib</c> matching block: <c>a[A:A+Size] == b[B:B+Size]</c>.</summary>
public readonly record struct MatchBlock(int A, int B, int Size);

/// <summary>
/// Port of CPython 3.14 <c>difflib.SequenceMatcher</c> without <c>isjunk</c> (fabric-tools and nbdime never
/// pass one). Same matching blocks, opcodes and ratios as Python, including the <c>autojunk</c>
/// "popular element" heuristic for sequences of 200+ items.
/// </summary>
public sealed class SequenceMatcher<T>
    where T : notnull
{
    private readonly IReadOnlyList<T> _a;
    private readonly IReadOnlyList<T> _b;
    private readonly IEqualityComparer<T> _comparer;
    private readonly Dictionary<T, List<int>> _b2j;
    private List<MatchBlock>? _matchingBlocks;
    private List<Opcode>? _opcodes;
    private Dictionary<T, int>? _fullBCount;

    public SequenceMatcher(IReadOnlyList<T> a, IReadOnlyList<T> b, bool autojunk = true, IEqualityComparer<T>? comparer = null)
    {
        _a = a;
        _b = b;
        _comparer = comparer ?? EqualityComparer<T>.Default;
        _b2j = new Dictionary<T, List<int>>(_comparer);
        for (var i = 0; i < b.Count; i++)
        {
            if (!_b2j.TryGetValue(b[i], out var indices))
            {
                _b2j[b[i]] = indices = [];
            }

            indices.Add(i);
        }

        var n = b.Count;
        if (autojunk && n >= 200)
        {
            var ntest = (n / 100) + 1;
            foreach (var popular in _b2j.Where(p => p.Value.Count > ntest).Select(p => p.Key).ToList())
            {
                _b2j.Remove(popular);
            }
        }
    }

    /// <summary>Longest matching block in <c>a[alo:ahi]</c> and <c>b[blo:bhi]</c> (Python tie-breaking).</summary>
    public MatchBlock FindLongestMatch(int alo, int ahi, int blo, int bhi)
    {
        int besti = alo, bestj = blo, bestsize = 0;
        var j2len = new Dictionary<int, int>();
        for (var i = alo; i < ahi; i++)
        {
            var newj2len = new Dictionary<int, int>();
            if (_b2j.TryGetValue(_a[i], out var indices))
            {
                foreach (var j in indices)
                {
                    if (j < blo)
                    {
                        continue;
                    }

                    if (j >= bhi)
                    {
                        break;
                    }

                    var k = newj2len[j] = j2len.GetValueOrDefault(j - 1) + 1;
                    if (k > bestsize)
                    {
                        besti = i - k + 1;
                        bestj = j - k + 1;
                        bestsize = k;
                    }
                }
            }

            j2len = newj2len;
        }

        // No isjunk: bjunk is empty, so only the non-junk extension loops can run. Popular elements are not
        // junk, so matches may still be extended across them here.
        while (besti > alo && bestj > blo && _comparer.Equals(_a[besti - 1], _b[bestj - 1]))
        {
            besti--;
            bestj--;
            bestsize++;
        }

        while (besti + bestsize < ahi && bestj + bestsize < bhi && _comparer.Equals(_a[besti + bestsize], _b[bestj + bestsize]))
        {
            bestsize++;
        }

        return new MatchBlock(besti, bestj, bestsize);
    }

    public IReadOnlyList<MatchBlock> GetMatchingBlocks()
    {
        if (_matchingBlocks is not null)
        {
            return _matchingBlocks;
        }

        int la = _a.Count, lb = _b.Count;
        var queue = new List<(int Alo, int Ahi, int Blo, int Bhi)> { (0, la, 0, lb) };
        var blocks = new List<MatchBlock>();
        while (queue.Count > 0)
        {
            var (alo, ahi, blo, bhi) = queue[^1];
            queue.RemoveAt(queue.Count - 1);
            var x = FindLongestMatch(alo, ahi, blo, bhi);
            if (x.Size > 0)
            {
                blocks.Add(x);
                if (alo < x.A && blo < x.B)
                {
                    queue.Add((alo, x.A, blo, x.B));
                }

                if (x.A + x.Size < ahi && x.B + x.Size < bhi)
                {
                    queue.Add((x.A + x.Size, ahi, x.B + x.Size, bhi));
                }
            }
        }

        blocks.Sort((p, q) => p.A != q.A ? p.A.CompareTo(q.A) : p.B != q.B ? p.B.CompareTo(q.B) : p.Size.CompareTo(q.Size));

        int i1 = 0, j1 = 0, k1 = 0;
        var nonAdjacent = new List<MatchBlock>();
        foreach (var (i2, j2, k2) in blocks)
        {
            if (i1 + k1 == i2 && j1 + k1 == j2)
            {
                k1 += k2;
            }
            else
            {
                if (k1 > 0)
                {
                    nonAdjacent.Add(new MatchBlock(i1, j1, k1));
                }

                (i1, j1, k1) = (i2, j2, k2);
            }
        }

        if (k1 > 0)
        {
            nonAdjacent.Add(new MatchBlock(i1, j1, k1));
        }

        nonAdjacent.Add(new MatchBlock(la, lb, 0));
        return _matchingBlocks = nonAdjacent;
    }

    public IReadOnlyList<Opcode> GetOpcodes()
    {
        if (_opcodes is not null)
        {
            return _opcodes;
        }

        int i = 0, j = 0;
        var answer = new List<Opcode>();
        foreach (var (ai, bj, size) in GetMatchingBlocks())
        {
            var tag = i < ai && j < bj ? "replace" : i < ai ? "delete" : j < bj ? "insert" : string.Empty;
            if (tag.Length > 0)
            {
                answer.Add(new Opcode(tag, i, ai, j, bj));
            }

            (i, j) = (ai + size, bj + size);
            if (size > 0)
            {
                answer.Add(new Opcode("equal", ai, i, bj, j));
            }
        }

        return _opcodes = answer;
    }

    public IEnumerable<List<Opcode>> GetGroupedOpcodes(int n = 3)
    {
        var codes = GetOpcodes().ToList();
        if (codes.Count == 0)
        {
            codes.Add(new Opcode("equal", 0, 1, 0, 1));
        }

        if (codes[0].Tag == "equal")
        {
            var c = codes[0];
            codes[0] = c with { I1 = Math.Max(c.I1, c.I2 - n), J1 = Math.Max(c.J1, c.J2 - n) };
        }

        if (codes[^1].Tag == "equal")
        {
            var c = codes[^1];
            codes[^1] = c with { I2 = Math.Min(c.I2, c.I1 + n), J2 = Math.Min(c.J2, c.J1 + n) };
        }

        var nn = n + n;
        var group = new List<Opcode>();
        foreach (var code in codes)
        {
            var (tag, i1, i2, j1, j2) = code;
            if (tag == "equal" && i2 - i1 > nn)
            {
                group.Add(new Opcode(tag, i1, Math.Min(i2, i1 + n), j1, Math.Min(j2, j1 + n)));
                yield return group;
                group = [];
                (i1, j1) = (Math.Max(i1, i2 - n), Math.Max(j1, j2 - n));
            }

            group.Add(new Opcode(tag, i1, i2, j1, j2));
        }

        if (group.Count > 0 && !(group.Count == 1 && group[0].Tag == "equal"))
        {
            yield return group;
        }
    }

    public double Ratio() => CalculateRatio(GetMatchingBlocks().Sum(m => m.Size), _a.Count + _b.Count);

    public double QuickRatio()
    {
        if (_fullBCount is null)
        {
            _fullBCount = new Dictionary<T, int>(_comparer);
            foreach (var elt in _b)
            {
                _fullBCount[elt] = _fullBCount.GetValueOrDefault(elt) + 1;
            }
        }

        var avail = new Dictionary<T, int>(_comparer);
        var matches = 0;
        foreach (var elt in _a)
        {
            var numb = avail.TryGetValue(elt, out var have) ? have : _fullBCount.GetValueOrDefault(elt);
            avail[elt] = numb - 1;
            if (numb > 0)
            {
                matches++;
            }
        }

        return CalculateRatio(matches, _a.Count + _b.Count);
    }

    public double RealQuickRatio() => CalculateRatio(Math.Min(_a.Count, _b.Count), _a.Count + _b.Count);

    private static double CalculateRatio(int matches, int length) => length > 0 ? 2.0 * matches / length : 1.0;
}

/// <summary>Python <c>difflib</c> helpers built on <see cref="SequenceMatcher{T}"/>.</summary>
public static class PyDifflib
{
    /// <summary>Matcher over the code points of two strings (Python indexes <c>str</c> by code point).</summary>
    public static SequenceMatcher<int> ForStrings(string a, string b, bool autojunk = true) =>
        new(PyText.CodePoints(a), PyText.CodePoints(b), autojunk);

    /// <summary>
    /// <c>difflib.unified_diff</c> (default <c>autojunk</c> matcher). Lines are emitted as Python does: content
    /// lines keep their own endings, header and hunk lines end with <paramref name="lineterm"/>.
    /// </summary>
    public static IEnumerable<string> UnifiedDiff(
        IReadOnlyList<string> a,
        IReadOnlyList<string> b,
        string fromFile = "",
        string toFile = "",
        string fromFileDate = "",
        string toFileDate = "",
        int n = 3,
        string lineterm = "\n")
    {
        var started = false;
        foreach (var group in new SequenceMatcher<string>(a, b, comparer: StringComparer.Ordinal).GetGroupedOpcodes(n))
        {
            if (!started)
            {
                started = true;
                var fromDate = fromFileDate.Length > 0 ? $"\t{fromFileDate}" : string.Empty;
                var toDate = toFileDate.Length > 0 ? $"\t{toFileDate}" : string.Empty;
                yield return $"--- {fromFile}{fromDate}{lineterm}";
                yield return $"+++ {toFile}{toDate}{lineterm}";
            }

            var (first, last) = (group[0], group[^1]);
            yield return $"@@ -{FormatRangeUnified(first.I1, last.I2)} +{FormatRangeUnified(first.J1, last.J2)} @@{lineterm}";
            foreach (var (tag, i1, i2, j1, j2) in group)
            {
                if (tag == "equal")
                {
                    for (var i = i1; i < i2; i++)
                    {
                        yield return " " + a[i];
                    }

                    continue;
                }

                if (tag is "replace" or "delete")
                {
                    for (var i = i1; i < i2; i++)
                    {
                        yield return "-" + a[i];
                    }
                }

                if (tag is "replace" or "insert")
                {
                    for (var j = j1; j < j2; j++)
                    {
                        yield return "+" + b[j];
                    }
                }
            }
        }
    }

    private static string FormatRangeUnified(int start, int stop)
    {
        var beginning = start + 1;
        var length = stop - start;
        if (length == 1)
        {
            return beginning.ToString(CultureInfo.InvariantCulture);
        }

        if (length == 0)
        {
            beginning--;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{beginning},{length}");
    }
}

/// <summary>Python <c>str</c> semantics that differ from .NET (code points, <c>splitlines</c>, ordering).</summary>
public static class PyText
{
    /// <summary>Unicode code points (Python <c>str</c> elements; lone surrogates kept as-is).</summary>
    public static int[] CodePoints(string text)
    {
        var points = new List<int>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                points.Add(char.ConvertToUtf32(text[i], text[i + 1]));
                i++;
            }
            else
            {
                points.Add(text[i]);
            }
        }

        return [.. points];
    }

    /// <summary>Python <c>len(str)</c> (code points).</summary>
    public static int Length(string text) => CodePoints(text).Length;

    /// <summary>Python <c>sorted()</c> order for <c>str</c> (by code point, not UTF-16 unit).</summary>
    public static int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null || y is null)
        {
            return x is null ? -1 : 1;
        }

        var (a, b) = (CodePoints(x), CodePoints(y));
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            if (a[i] != b[i])
            {
                return a[i].CompareTo(b[i]);
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    /// <summary>Comparer for Python string ordering.</summary>
    public static IComparer<string> Comparer { get; } = Comparer<string>.Create(Compare);

    /// <summary>
    /// Python <c>str.splitlines(keepends)</c>: splits on <c>\n</c>, <c>\r</c>, <c>\r\n</c>, <c>\v</c>, <c>\f</c>,
    /// <c>\x1c</c>–<c>\x1e</c>, <c>\x85</c>, <c>\u2028</c>, <c>\u2029</c>; no trailing empty item.
    /// </summary>
    public static List<string> SplitLines(string text, bool keepEnds = false)
    {
        var lines = new List<string>();
        var start = 0;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (IsLineBreak(c))
            {
                var end = i + 1;
                if (c == '\r' && end < text.Length && text[end] == '\n')
                {
                    end++;
                }

                lines.Add(keepEnds ? text[start..end] : text[start..i]);
                start = i = end;
            }
            else
            {
                i++;
            }
        }

        if (start < text.Length)
        {
            lines.Add(text[start..]);
        }

        return lines;
    }

    /// <summary>Python text-mode read: universal newlines (<c>\r\n</c> and <c>\r</c> become <c>\n</c>).</summary>
    public static string UniversalNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>Decode UTF-8, dropping a leading BOM (Python <c>encoding="utf-8-sig"</c>).</summary>
    public static string DecodeUtf8Sig(byte[] raw)
    {
        var text = new UTF8Encoding(false, true).GetString(raw);
        return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
    }

    private static bool IsLineBreak(char c) =>
        c is '\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or '\u2028' or '\u2029';
}
