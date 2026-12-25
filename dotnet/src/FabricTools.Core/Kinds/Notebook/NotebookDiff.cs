using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FabricTools.Compat;

namespace FabricTools.Kinds.Notebook;

/// <summary>nbdime diff operation.</summary>
public enum DiffOp
{
    Add,
    Remove,
    Replace,
    AddRange,
    RemoveRange,
    Patch,
}

/// <summary>
/// One nbdime diff entry. Sequence entries use <see cref="Index"/>, mapping entries <see cref="Name"/>. A changed
/// string is a single <see cref="DiffOp.Patch"/> entry carrying <see cref="NewText"/>: nbdime's line/char string
/// diff is only ever printed by re-rendering old vs new text, so the new value is all the printer needs.
/// </summary>
public sealed record DiffEntry(
    DiffOp Op,
    int Index = 0,
    string? Name = null,
    JsonNode? Value = null,
    JsonArray? ValueList = null,
    int Length = 0,
    IReadOnlyList<DiffEntry>? Diff = null,
    string? NewText = null)
{
    public string KeyText => Name ?? Index.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Port of the parts of nbdime 4 used by <c>notebook compare</c>: <c>diff_notebooks</c> with
/// <c>set_notebook_diff_targets(sources=True, outputs=not ignore_outputs, attachments=False, metadata=False,
/// identifier=False, details=False)</c> and <c>pretty_print_notebook_diff</c> with the built-in difflib
/// renderer (Python uses <c>git diff</c> instead when git is on PATH).
/// </summary>
public static partial class NotebookDiff
{
    private const string Ind = "  ";
    private const int MaxWidth = 78;
    private const int TextMimedataMaxCompareLength = 10000;
    private const int StreamMaxCompareLength = 1000;

    // nbdime col_const[True] (colorama codes).
    private const string Keep = "   ";
    private const string Remove = "\u001b[31m-  ";
    private const string Add = "\u001b[32m+  ";
    private const string Info = "\u001b[34m\u001b[1m## ";
    private const string Reset = "\u001b[0m";

    private static readonly string[] SplitMimes = ["text/", "image/svg+xml", "application/javascript", "application/json"];

    private delegate bool Predicate(JsonNode? x, JsonNode? y);

    private delegate List<DiffEntry> Differ(JsonNode? a, JsonNode? b, string path, DiffConfig config);

    /// <summary>
    /// Load a notebook the way <c>_load_notebook_for_diff</c> does: normalized ipynb, then nbformat
    /// <c>rejoin_lines</c> + <c>strip_transient</c>, then cell ids dropped.
    /// </summary>
    public static JsonObject LoadForDiff(string path) => PrepareForDiff(NotebookDefinition.ReadIpynb(path));

    /// <summary>nbformat <c>reads</c> post-processing plus cell-id removal on an already normalized notebook.</summary>
    public static JsonObject PrepareForDiff(JsonObject normalized)
    {
        var nb = normalized.DeepClone().AsObject();
        RejoinLines(nb);
        StripTransient(nb);
        foreach (var cell in Cells(nb))
        {
            cell.Remove("id");
        }

        return nb;
    }

    /// <summary><c>diff_notebooks(a, b)</c> under the compare targets.</summary>
    public static IReadOnlyList<DiffEntry> DiffNotebooks(JsonObject a, JsonObject b, bool ignoreOutputs) =>
        Diff(a, b, string.Empty, DiffConfig.Notebook(ignoreOutputs));

    /// <summary><c>pretty_print_notebook_diff(afn, bfn, a, di)</c> with colours (empty when <paramref name="diff"/> is empty).</summary>
    public static string PrettyPrint(string leftLabel, string rightLabel, JsonObject a, IReadOnlyList<DiffEntry> diff)
    {
        if (diff.Count == 0)
        {
            return string.Empty;
        }

        var p = new Printer();
        p.Write($"nbdiff {leftLabel} {rightLabel}\n--- {leftLabel}  (no timestamp)\n+++ {rightLabel}  (no timestamp)\n");
        p.PrintDiff(a, diff, string.Empty);
        return p.ToString();
    }

    // ---- nbformat reads -------------------------------------------------------------------------------------

    private static IEnumerable<JsonObject> Cells(JsonObject nb) =>
        nb["cells"] is JsonArray cells ? cells.OfType<JsonObject>() : [];

    private static void RejoinLines(JsonObject nb)
    {
        foreach (var cell in Cells(nb))
        {
            if (cell["source"] is JsonArray source)
            {
                cell["source"] = JoinStrings(source);
            }

            if (cell["attachments"] is JsonObject attachments)
            {
                foreach (var (_, attachment) in attachments)
                {
                    if (attachment is JsonObject bundle)
                    {
                        RejoinMimeBundle(bundle);
                    }
                }
            }

            if (cell["cell_type"] is JsonValue type && PyValue.IsStr(type) && PyValue.Str(type) == "code" && cell["outputs"] is JsonArray outputs)
            {
                foreach (var output in outputs.OfType<JsonObject>())
                {
                    var outputType = PyValue.IsStr(output["output_type"]) ? PyValue.Str(output["output_type"]) : string.Empty;
                    if (outputType is "execute_result" or "display_data")
                    {
                        if (output["data"] is JsonObject data)
                        {
                            RejoinMimeBundle(data);
                        }
                    }
                    else if (outputType.Length > 0 && output["text"] is JsonArray text)
                    {
                        output["text"] = JoinStrings(text);
                    }
                }
            }
        }
    }

    private static void RejoinMimeBundle(JsonObject data)
    {
        foreach (var key in data.Select(p => p.Key).ToList())
        {
            var isJsonMime = key == "application/json" || (key.StartsWith("application/", StringComparison.Ordinal) && key.EndsWith("+json", StringComparison.Ordinal));
            if (!isJsonMime && data[key] is JsonArray lines && lines.All(PyValue.IsStr))
            {
                data[key] = JoinStrings(lines);
            }
        }
    }

    private static JsonValue JoinStrings(JsonArray lines) =>
        JsonValue.Create(string.Concat(lines.Select(l => PyValue.IsStr(l) ? PyValue.Str(l) : string.Empty)));

    private static void StripTransient(JsonObject nb)
    {
        if (nb["metadata"] is JsonObject metadata)
        {
            metadata.Remove("orig_nbformat");
            metadata.Remove("orig_nbformat_minor");
            metadata.Remove("signature");
        }

        foreach (var cell in Cells(nb))
        {
            (cell["metadata"] as JsonObject)?.Remove("trusted");
        }
    }

    // ---- configuration --------------------------------------------------------------------------------------

    private sealed class DiffConfig
    {
        private readonly Func<string, IReadOnlyList<Predicate>> _predicates;
        private readonly Func<string, Differ> _differs;
        private readonly HashSet<string> _atomicPaths;

        private DiffConfig(Func<string, IReadOnlyList<Predicate>> predicates, Func<string, Differ> differs, HashSet<string> atomicPaths)
        {
            _predicates = predicates;
            _differs = differs;
            _atomicPaths = atomicPaths;
        }

        /// <summary>nbdime <c>DiffConfig()</c>: <c>==</c> everywhere, generic <c>diff</c>.</summary>
        public static DiffConfig Default { get; } = new(_ => [Eq], _ => Diff, []);

        public static DiffConfig Notebook(bool ignoreOutputs)
        {
            DiffConfig? config = null;

            // compare_outputs_approximate aligns outputs with the configured /cells/*/outputs differ.
            bool Moderate(JsonNode? x, JsonNode? y) =>
                CompareCellModerate(x, y, (xo, yo) => config!.Differ("/cells/*/outputs")(xo, yo, "/cells/*/outputs", config));

            IReadOnlyList<Predicate> cells = [CompareCellApproximate, Moderate, CompareCellStrict, CompareCellByIds];
            IReadOnlyList<Predicate> outputs = [CompareOutputApproximate, CompareOutputStrict];
            Differ outputsDiffer = ignoreOutputs ? DiffIgnore : DiffSequenceMultilevel;
            var differs = new Dictionary<string, Differ>(StringComparer.Ordinal)
            {
                ["/cells"] = DiffSequenceMultilevel,
                ["/cells/*"] = DiffIgnoreKeys(Diff, "execution_count"),
                ["/cells/*/source"] = DiffStringLines,
                ["/cells/*/outputs"] = outputsDiffer,
                ["/cells/*/outputs/*"] = DiffIgnoreKeys(DiffSingleOutputs, "execution_count"),
                ["/cells/*/attachments"] = DiffIgnore,
                ["/metadata"] = DiffIgnore,
                ["/cells/*/id"] = DiffIgnore,
                ["/cells/*/metadata"] = DiffIgnore,
                ["/cells/*/outputs/*/metadata"] = DiffIgnore,
            };
            config = new DiffConfig(
                path => path switch
                {
                    "/cells" => cells,
                    "/cells/*/outputs" => outputs,
                    _ => [Eq],
                },
                path => differs.GetValueOrDefault(path, Diff),
                new HashSet<string>(StringComparer.Ordinal) { "/cells/*/id" });
            return config;
        }

        public IReadOnlyList<Predicate> Predicates(string path) => _predicates(path.Length == 0 ? "/" : path);

        public Differ Differ(string path) => _differs(path);

        public bool IsAtomic(JsonNode? x, string path) =>
            _atomicPaths.Contains(path) || PyValue.TypeOf(x) is not (PyType.Str or PyType.List or PyType.Dict);
    }

    // ---- generic diff ---------------------------------------------------------------------------------------

    private static bool Eq(JsonNode? x, JsonNode? y) => PyValue.Equal(x, y);

    private static List<DiffEntry> DiffIgnore(JsonNode? a, JsonNode? b, string path, DiffConfig config) => [];

    private static Differ DiffIgnoreKeys(Differ inner, string key) =>
        (a, b, path, config) => [.. inner(a, b, path, config).Where(e => e.Name != key)];

    private static List<DiffEntry> Diff(JsonNode? a, JsonNode? b, string path, DiffConfig config)
    {
        var (ta, tb) = (PyValue.TypeOf(a), PyValue.TypeOf(b));
        return (ta, tb) switch
        {
            (PyType.List, PyType.List) => DiffLists(a!.AsArray(), b!.AsArray(), path, config),
            (PyType.Dict, PyType.Dict) => DiffDicts(a!.AsObject(), b!.AsObject(), path, config),
            (PyType.Str, PyType.Str) => DiffStrings(PyValue.Str(a), PyValue.Str(b)),
            _ => throw new InvalidOperationException("Can currently only diff list, dict, or str objects."),
        };
    }

    private static List<DiffEntry> DiffStrings(string a, string b) =>
        string.Equals(a, b, StringComparison.Ordinal) ? [] : [new DiffEntry(DiffOp.Patch, NewText: b)];

    private static List<DiffEntry> DiffStringLines(JsonNode? a, JsonNode? b, string path, DiffConfig config) =>
        PyValue.IsStr(a) && PyValue.IsStr(b) ? DiffStrings(PyValue.Str(a), PyValue.Str(b)) : Diff(a, b, path, config);

    private static List<DiffEntry> DiffSequenceMultilevel(JsonNode? a, JsonNode? b, string path, DiffConfig config)
    {
        var (la, lb) = (a!.AsArray(), b!.AsArray());
        var snakes = ComputeSnakesMultilevel(la, lb, config.Predicates(path), (0, 0, la.Count, lb.Count), null);
        return ComputeDiffFromSnakes(la, lb, snakes, path, config);
    }

    private static List<DiffEntry> DiffLists(JsonArray a, JsonArray b, string path, DiffConfig config)
    {
        var compares = config.Predicates(path);
        if (compares.Count > 1)
        {
            return DiffSequenceMultilevel(a, b, path, config);
        }

        var shallow = DiffSequenceBruteforce(a, b, compares[0]);
        var subpath = path + "/*";
        var diffit = config.Differ(subpath);
        int i = 0, j = 0;
        var di = new SequenceDiffBuilder();
        for (var ie = 0; ie <= shallow.Count; ie++)
        {
            int n, askip, bskip;
            DiffEntry? e = null;
            if (ie < shallow.Count)
            {
                e = shallow[ie];
                n = Math.Max(0, e.Index - i);
                (askip, bskip) = e.Op switch
                {
                    DiffOp.AddRange => (0, e.ValueList!.Count),
                    DiffOp.RemoveRange => (e.Length, 0),
                    _ => (1, 1),
                };
            }
            else
            {
                n = a.Count - i;
                (askip, bskip) = (0, 0);
            }

            for (var k = 0; k < n; k++)
            {
                var aval = a[i + k];
                if (!config.IsAtomic(aval, subpath))
                {
                    var cd = diffit(aval, b[j + k], subpath, config);
                    di.Patch(i + k, cd);
                }
            }

            i += n + askip;
            j += n + bskip;
            if (e is not null)
            {
                di.Append(e);
            }
        }

        return di.Validated();
    }

    private static List<DiffEntry> DiffDicts(JsonObject a, JsonObject b, string path, DiffConfig config)
    {
        var di = new MappingDiffBuilder();
        foreach (var key in a.Select(p => p.Key).Where(k => !b.ContainsKey(k)).Order(PyText.Comparer))
        {
            di.Append(new DiffEntry(DiffOp.Remove, Name: key));
        }

        foreach (var key in a.Select(p => p.Key).Where(b.ContainsKey).Order(PyText.Comparer))
        {
            var (avalue, bvalue) = (a[key], b[key]);
            var subpath = $"{path}/{key}";
            if (PyValue.TypeOf(avalue) == PyValue.TypeOf(bvalue) && !config.IsAtomic(avalue, subpath))
            {
                di.Patch(key, config.Differ(subpath)(avalue, bvalue, subpath, config));
            }
            else if (!PyValue.Equal(avalue, bvalue))
            {
                di.Append(new DiffEntry(DiffOp.Replace, Name: key, Value: bvalue?.DeepClone()));
            }
        }

        foreach (var key in b.Select(p => p.Key).Where(k => !a.ContainsKey(k)).Order(PyText.Comparer))
        {
            di.Append(new DiffEntry(DiffOp.Add, Name: key, Value: b[key]?.DeepClone()));
        }

        return di.Validated();
    }

    // ---- snakes / bruteforce LCS ----------------------------------------------------------------------------

    private static List<(int I, int J, int N)> ComputeSnakes(JsonArray a, JsonArray b, Predicate compare, (int I0, int J0, int I1, int J1) rect)
    {
        var (i0, j0, i1, j1) = rect;
        var subA = Enumerable.Range(i0, i1 - i0).Select(i => a[i]).ToList();
        var subB = Enumerable.Range(j0, j1 - j0).Select(j => b[j]).ToList();
        var (ai, bi) = LcsIndices(subA, subB, compare);
        var snakes = new List<(int I, int J, int N)> { (0, 0, 0) };
        for (var r = 0; r < ai.Count; r++)
        {
            var (i, j) = (ai[r], bi[r]);
            // nbdime compares the snake start (not its end) with the next index pair.
            var last = snakes[^1];
            if (last.I == i && last.J == j)
            {
                snakes[^1] = (last.I, last.J, last.N + 1);
            }
            else
            {
                snakes.Add((i, j, 1));
            }
        }

        if (snakes[0].N == 0)
        {
            snakes.RemoveAt(0);
        }

        return [.. snakes.Select(s => (s.I + i0, s.J + j0, s.N))];
    }

    private static List<(int I, int J, int N)> ComputeSnakesMultilevel(
        JsonArray a, JsonArray b, IReadOnlyList<Predicate> compares, (int I0, int J0, int I1, int J1) rect, int? level)
    {
        var lvl = level ?? compares.Count - 1;
        var snakes = ComputeSnakes(a, b, compares[lvl], rect);
        if (lvl == 0)
        {
            return snakes;
        }

        var newSnakes = new List<(int I, int J, int N)> { (0, 0, 0) };
        var (i0, j0, i1, j1) = rect;
        foreach (var (i, j, n) in snakes.Append((i1, j1, 0)))
        {
            if (i > i0 && j > j0)
            {
                newSnakes.AddRange(ComputeSnakesMultilevel(a, b, compares, (i0, j0, i, j), lvl - 1));
            }

            if (n > 0)
            {
                var (li, lj, ln) = newSnakes[^1];
                if (li + ln == i && lj + ln == j)
                {
                    newSnakes[^1] = (li, lj, ln + n);
                }
                else
                {
                    newSnakes.Add((i, j, n));
                }
            }

            (i0, j0) = (i + n, j + n);
        }

        if (newSnakes[0].N == 0)
        {
            newSnakes.RemoveAt(0);
        }

        return newSnakes;
    }

    private static List<DiffEntry> ComputeDiffFromSnakes(JsonArray a, JsonArray b, List<(int I, int J, int N)> snakes, string path, DiffConfig config)
    {
        var subpath = path + "/*";
        var diffit = config.Differ(subpath);
        var di = new SequenceDiffBuilder();
        int i0 = 0, j0 = 0;
        foreach (var (i, j, n) in snakes.Append((a.Count, b.Count, 0)))
        {
            if (i > i0)
            {
                di.RemoveRange(i0, i - i0);
            }

            if (j > j0)
            {
                di.AddRange(i0, Slice(b, j0, j));
            }

            for (var k = 0; k < n; k++)
            {
                di.Patch(i + k, diffit(a[i + k], b[j + k], subpath, config));
            }

            (i0, j0) = (i + n, j + n);
        }

        return di.Validated();
    }

    private static (List<int> A, List<int> B) LcsIndices(List<JsonNode?> a, List<JsonNode?> b, Predicate compare)
    {
        int n = a.Count, m = b.Count;
        var g = new bool[n, m];
        for (var x = 0; x < n; x++)
        {
            for (var y = 0; y < m; y++)
            {
                g[x, y] = compare(a[x], b[y]);
            }
        }

        var r = new int[n + 1, m + 1];
        for (var x = 1; x <= n; x++)
        {
            for (var y = 1; y <= m; y++)
            {
                r[x, y] = g[x - 1, y - 1] ? r[x - 1, y - 1] + 1 : Math.Max(r[x - 1, y], r[x, y - 1]);
            }
        }

        var (ai, bi) = (new List<int>(), new List<int>());
        int i = n, j = m;
        while (i > 0 && j > 0)
        {
            if (g[i - 1, j - 1])
            {
                i--;
                j--;
                ai.Add(i);
                bi.Add(j);
            }
            else if (r[i, j] == r[i - 1, j])
            {
                i--;
            }
            else
            {
                j--;
            }
        }

        ai.Reverse();
        bi.Reverse();
        return (ai, bi);
    }

    private static List<DiffEntry> DiffSequenceBruteforce(JsonArray a, JsonArray b, Predicate compare)
    {
        var (ai, bi) = LcsIndices([.. a], [.. b], compare);
        var di = new SequenceDiffBuilder();
        int x = 0, y = 0;
        for (var r = 0; r < ai.Count; r++)
        {
            var (i, j) = (ai[r], bi[r]);
            if (i > x)
            {
                di.RemoveRange(x, i - x);
            }

            if (j > y)
            {
                di.AddRange(x, Slice(b, y, j));
            }

            (x, y) = (i + 1, j + 1);
        }

        if (x < a.Count)
        {
            di.RemoveRange(x, a.Count - x);
        }

        if (y < b.Count)
        {
            di.AddRange(x, Slice(b, y, b.Count));
        }

        return di.Validated();
    }

    private static JsonArray Slice(JsonArray list, int start, int stop) =>
        [.. Enumerable.Range(start, Math.Max(0, stop - start)).Select(k => list[k]?.DeepClone())];

    private sealed class SequenceDiffBuilder
    {
        private readonly List<DiffEntry> _diff = [];

        public List<DiffEntry> Validated() => _diff;

        public void Append(DiffEntry entry)
        {
            var pos = _diff.Count;
            if (entry.Op == DiffOp.AddRange)
            {
                while (pos > 0 && _diff[pos - 1].Index >= entry.Index)
                {
                    pos--;
                }
            }
            else
            {
                while (pos > 0 && _diff[pos - 1].Index > entry.Index)
                {
                    pos--;
                }
            }

            _diff.Insert(pos, entry);
        }

        public void Patch(int key, List<DiffEntry> diff)
        {
            if (diff.Count > 0)
            {
                Append(new DiffEntry(DiffOp.Patch, Index: key, Diff: diff));
            }
        }

        public void AddRange(int key, JsonArray values)
        {
            if (values.Count > 0)
            {
                Append(new DiffEntry(DiffOp.AddRange, Index: key, ValueList: values));
            }
        }

        public void RemoveRange(int key, int length)
        {
            if (length > 0)
            {
                Append(new DiffEntry(DiffOp.RemoveRange, Index: key, Length: length));
            }
        }
    }

    private sealed class MappingDiffBuilder
    {
        private readonly Dictionary<string, DiffEntry> _diff = new(StringComparer.Ordinal);

        public List<DiffEntry> Validated() => [.. _diff.Values.OrderBy(e => e.Name!, PyText.Comparer)];

        public void Append(DiffEntry entry) => _diff.Add(entry.Name!, entry);

        public void Patch(string key, List<DiffEntry> diff)
        {
            if (diff.Count > 0)
            {
                Append(new DiffEntry(DiffOp.Patch, Name: key, Diff: diff));
            }
        }
    }

    // ---- notebook differs -----------------------------------------------------------------------------------

    private static List<DiffEntry> DiffSingleOutputs(JsonNode? a, JsonNode? b, string path, DiffConfig config)
    {
        var (oa, ob) = (a!.AsObject(), b!.AsObject());
        var outputType = PyValue.IsStr(oa["output_type"]) ? PyValue.Str(oa["output_type"]) : null;
        if (outputType is "execute_result" or "display_data")
        {
            var di = new MappingDiffBuilder();
            var aConj = oa.DeepClone().AsObject();
            aConj.Remove("data");
            var bConj = ob.DeepClone().AsObject();
            bConj.Remove("data");
            foreach (var e in Diff(aConj, bConj, string.Empty, DiffConfig.Default))
            {
                di.Append(e);
            }

            di.Patch("data", DiffMimeBundle(oa["data"], ob["data"]));
            return di.Validated();
        }

        return Diff(a, b, string.Empty, config);
    }

    private static List<DiffEntry> DiffMimeBundle(JsonNode? a, JsonNode? b)
    {
        if (a is not JsonObject da || b is not JsonObject db)
        {
            throw new InvalidOperationException("MIME bundles should be dictionaries.");
        }

        var di = new MappingDiffBuilder();
        foreach (var key in da.Select(p => p.Key).Where(k => !db.ContainsKey(k)).Order(PyText.Comparer))
        {
            di.Append(new DiffEntry(DiffOp.Remove, Name: key));
        }

        foreach (var key in da.Select(p => p.Key).Where(db.ContainsKey).Order(PyText.Comparer))
        {
            var (avalue, bvalue) = (da[key], db[key]);
            if (PyValue.IsStr(avalue) && PyValue.IsStr(bvalue) && PyValue.Str(avalue) == PyValue.Str(bvalue))
            {
                continue;
            }

            var mimetype = key.ToLowerInvariant();
            if (SplitMimes.Any(m => mimetype.StartsWith(m, StringComparison.Ordinal)))
            {
                di.Patch(key, Diff(avalue, bvalue, string.Empty, DiffConfig.Default));
            }
            else if (!PyValue.Equal(avalue, bvalue))
            {
                di.Append(new DiffEntry(DiffOp.Replace, Name: key, Value: bvalue?.DeepClone()));
            }
        }

        foreach (var key in db.Select(p => p.Key).Where(k => !da.ContainsKey(k)).Order(PyText.Comparer))
        {
            di.Append(new DiffEntry(DiffOp.Add, Name: key, Value: db[key]?.DeepClone()));
        }

        return di.Validated();
    }

    // ---- predicates -----------------------------------------------------------------------------------------

    private static JsonNode? Get(JsonNode? node, string key) => (node as JsonObject)?[key];

    private static string Text(JsonNode? node) => node switch
    {
        JsonArray lines => string.Concat(lines.Select(l => PyValue.IsStr(l) ? PyValue.Str(l) : string.Empty)),
        _ when PyValue.IsStr(node) => PyValue.Str(node),
        _ => string.Empty,
    };

    /// <summary>nbdime <c>compare_strings_approximate</c>.</summary>
    internal static bool CompareStringsApproximate(string x, string y, double threshold = 0.7, int? maxlen = null)
    {
        if ((x.Length > 0) != (y.Length > 0))
        {
            return false;
        }

        if (string.Equals(x, y, StringComparison.Ordinal))
        {
            return true;
        }

        var (cx, cy) = (PyText.CodePoints(x), PyText.CodePoints(y));
        var s = new SequenceMatcher<int>(cx, cy, autojunk: false);
        if (s.RealQuickRatio() < threshold || s.QuickRatio() < threshold)
        {
            return false;
        }

        if (maxlen is { } max && cx.Length > max && cy.Length > max)
        {
            return false;
        }

        return s.Ratio() > threshold;
    }

    private static bool CompareTextApproximate(string x, string y, int? maxlen = null)
    {
        if ((x.Length > 0) != (y.Length > 0))
        {
            return false;
        }

        if (PyText.Length(x) < 10 && PyText.Length(y) < 10)
        {
            return true;
        }

        return CompareStringsApproximate(x, y, 0.7, maxlen);
    }

    private static bool CompareTextStrict(string x, string y, int? maxlen = null) =>
        string.Equals(x, y, StringComparison.Ordinal) || CompareStringsApproximate(x, y, 0.95, maxlen);

    [GeneratedRegex("^(?:[a-z0-9+/]{4})*(?:[a-z0-9+/]{2}==|[a-z0-9+/]{3}=)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Base64Data();

    [GeneratedRegex("0x[a-f0-9]{8,16}", RegexOptions.IgnoreCase)]
    private static partial Regex Pointer();

    private static bool IsBase64(string text) =>
        PyText.Length(text) >= 64 && Base64Data().IsMatch(string.Concat(PyText.SplitLines(text)));

    private static bool CompareMimedata(string mimetype, JsonNode? x, JsonNode? y, bool strict)
    {
        mimetype = mimetype.ToLowerInvariant();
        bool CompareText(JsonNode? p, JsonNode? q) =>
            strict ? CompareTextStrict(Text(p), Text(q), TextMimedataMaxCompareLength) : CompareTextApproximate(Text(p), Text(q), TextMimedataMaxCompareLength);

        if (mimetype == "text/plain" && PyValue.IsStr(x) && PyValue.IsStr(y))
        {
            var (sx, sy) = (PyValue.Str(x), PyValue.Str(y));
            if (!sx.Contains('\n', StringComparison.Ordinal) && !sy.Contains('\n', StringComparison.Ordinal)
                && Pointer().Split(sx).SequenceEqual(Pointer().Split(sy), StringComparer.Ordinal))
            {
                return true;
            }
        }

        if (mimetype.StartsWith("text/", StringComparison.Ordinal))
        {
            return CompareText(x, y);
        }

        if (PyValue.IsStr(x) && PyValue.IsStr(y))
        {
            var (sx, sy) = (PyValue.Str(x), PyValue.Str(y));
            return IsBase64(sx) ? sx.Length == sy.Length && sx == sy : CompareText(x, y);
        }

        return PyValue.Equal(x, y);
    }

    private static bool CompareMimebundle(JsonNode? x, JsonNode? y, bool strict)
    {
        if (x is null && y is null)
        {
            return true;
        }

        if (x is not JsonObject bx || y is not JsonObject by)
        {
            return false;
        }

        if (bx.Count != by.Count || bx.Any(p => !by.ContainsKey(p.Key)))
        {
            return false;
        }

        return bx.All(p => CompareMimedata(p.Key, p.Value, by[p.Key], strict));
    }

    private static bool CompareTracebacks(JsonNode? xt, JsonNode? yt)
    {
        if (xt is not JsonArray xs || yt is not JsonArray ys || xs.Count != ys.Count)
        {
            return false;
        }

        for (var i = 0; i < xs.Count; i++)
        {
            if (!CompareStringsApproximate(Text(xs[i]), Text(ys[i])))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameKeys(JsonObject x, JsonObject y) => x.Count == y.Count && x.All(p => y.ContainsKey(p.Key));

    private static bool CompareOutputApproximate(JsonNode? xn, JsonNode? yn)
    {
        var (x, y) = (xn!.AsObject(), yn!.AsObject());
        var ot = x["output_type"];
        if (!PyValue.Equal(ot, y["output_type"]) || !SameKeys(x, y))
        {
            return false;
        }

        var handled = new HashSet<string>(StringComparer.Ordinal) { "output_type", "metadata", "execution_count" };
        var type = PyValue.IsStr(ot) ? PyValue.Str(ot) : null;
        if (type == "stream")
        {
            if (!PyValue.Equal(x["name"], y["name"]) || !CompareStringsApproximate(Text(x["text"]), Text(y["text"]), maxlen: StreamMaxCompareLength))
            {
                return false;
            }

            handled.UnionWith(["name", "text"]);
        }
        else if (type == "error")
        {
            if (!PyValue.Equal(x["ename"], y["ename"]) || !PyValue.Equal(x["evalue"], y["evalue"]) || !CompareTracebacks(x["traceback"], y["traceback"]))
            {
                return false;
            }

            handled.UnionWith(["ename", "evalue", "traceback"]);
        }
        else if (type is "display_data" or "execute_result")
        {
            if (!CompareMimebundle(x["data"], y["data"], strict: false))
            {
                return false;
            }

            handled.Add("data");
        }

        return x.Where(p => !handled.Contains(p.Key)).All(p => PyValue.Equal(p.Value, y[p.Key]));
    }

    private static bool CompareOutputStrict(JsonNode? xn, JsonNode? yn)
    {
        var (x, y) = (xn!.AsObject(), yn!.AsObject());
        if (!PyValue.Equal(x["output_type"], y["output_type"]) || !SameKeys(x, y))
        {
            return false;
        }

        if (x.Where(p => p.Key is not ("output_type" or "data")).Any(p => !PyValue.Equal(p.Value, y[p.Key])))
        {
            return false;
        }

        return CompareMimebundle(Get(x, "data"), Get(y, "data"), strict: true);
    }

    private static bool CompareCellApproximate(JsonNode? x, JsonNode? y) =>
        PyValue.Equal(Get(x, "cell_type"), Get(y, "cell_type")) && CompareTextApproximate(Text(Get(x, "source")), Text(Get(y, "source")));

    private static JsonArray OutputsOrEmpty(JsonNode? cell) =>
        Get(cell, "outputs") is JsonArray outputs ? outputs : [];

    private static bool IsCode(JsonNode? cell) => PyValue.IsStr(Get(cell, "cell_type")) && PyValue.Str(Get(cell, "cell_type")) == "code";

    private static bool CompareCellModerate(JsonNode? x, JsonNode? y, Func<JsonArray, JsonArray, List<DiffEntry>> alignOutputs)
    {
        if (!CompareCellApproximate(x, y))
        {
            return false;
        }

        if (IsCode(x))
        {
            var (xop, yop) = (OutputsOrEmpty(x), OutputsOrEmpty(y));
            if ((xop.Count > 0) != (yop.Count > 0))
            {
                return false;
            }

            return alignOutputs(xop, yop).All(e => e.Op == DiffOp.Patch);
        }

        return true;
    }

    private static bool CompareCellStrict(JsonNode? x, JsonNode? y)
    {
        if (!PyValue.Equal(Get(x, "cell_type"), Get(y, "cell_type")) || !CompareTextStrict(Text(Get(x, "source")), Text(Get(y, "source"))))
        {
            return false;
        }

        if (IsCode(x))
        {
            var (xop, yop) = (OutputsOrEmpty(x), OutputsOrEmpty(y));
            if (xop.Count != yop.Count)
            {
                return false;
            }

            for (var i = 0; i < xop.Count; i++)
            {
                if (!CompareOutputStrict(xop[i], yop[i]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool CompareCellByIds(JsonNode? x, JsonNode? y) =>
        Get(x, "id") is { } xid && Get(y, "id") is { } yid && PyValue.Equal(xid, yid);

    // ---- pretty print ---------------------------------------------------------------------------------------

    [GeneratedRegex("^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$")]
    private static partial Regex Base64Print();

    [GeneratedRegex(@"^[-+]?\d+$")]
    private static partial Regex IntSegment();

    private static string TrimBase64(string s)
    {
        if (PyText.Length(s) > 64 && Base64Print().IsMatch(s.Replace("\n", string.Empty, StringComparison.Ordinal)))
        {
#pragma warning disable CA5351 // Not security: nbdime prints an md5 prefix of snipped base64 data; parity needs the same hash.
            var hash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(s)));
#pragma warning restore CA5351
            return $"{s[..8]}...<snip base64, md5={hash[..16]}...>";
        }

        return s;
    }

    private static string FormatValue(JsonNode? v) => PyValue.IsStr(v) ? TrimBase64(PyValue.Str(v)) : PyValue.Repr(v);

    private static string StarPath(string path)
    {
        var parts = path.Trim('/').Split('/').Where(x => x.Length > 0).Select(x => IntSegment().IsMatch(x) ? "*" : x);
        var joined = string.Join('/', parts.Where(x => x is not ("" or "/")));
        return joined.StartsWith('/') ? joined : "/" + joined;
    }

    private sealed class Printer
    {
        private static readonly string[] OutputItemKeys = ["output_type", "execution_count", "name", "text", "data", "ename", "evalue", "traceback"];
        private static readonly HashSet<string> KnownCellMetadataKeys = new(StringComparer.Ordinal) { "collapsed", "autoscroll", "deletable", "format", "name", "tags" };
        private static readonly HashSet<string> CellExcludeKeys = new(StringComparer.Ordinal) { "cell_type", "source", "execution_count", "outputs", "metadata", "id", "attachment" };

        private readonly StringBuilder _out = new();

        public override string ToString() => _out.ToString();

        public void Write(string text) => _out.Append(text);

        public void PrintDiff(JsonNode? a, IReadOnlyList<DiffEntry> di, string path)
        {
            switch (PyValue.TypeOf(a))
            {
                case PyType.Dict:
                    foreach (var e in di.OrderBy(e => e.Name!, PyText.Comparer))
                    {
                        PrintDiffEntry(a, e, path);
                    }

                    break;
                case PyType.List:
                    foreach (var e in di)
                    {
                        PrintDiffEntry(a, e, path);
                    }

                    break;
                case PyType.Str:
                    PrintStringDiff(PyValue.Str(a), di, path);
                    break;
                default:
                    throw new InvalidOperationException($"Invalid type {PyValue.TypeName(a, "NotebookNode")} for diff presentation.");
            }
        }

        private void PrintDiffEntry(JsonNode? a, DiffEntry e, string path)
        {
            var nextpath = $"{path}/{e.KeyText}";
            JsonNode? At() => e.Name is not null ? a!.AsObject()[e.Name] : a!.AsArray()[e.Index];

            switch (e.Op)
            {
                case DiffOp.Patch:
                    PrintDiff(At(), e.Diff!, nextpath);
                    return;
                case DiffOp.AddRange:
                    Action("inserted before", nextpath);
                    ValueAt(e.ValueList, path, Add);
                    break;
                case DiffOp.RemoveRange:
                    var keyrange = e.Length > 1 ? $"{nextpath}-{e.Index + e.Length - 1}" : nextpath;
                    Action("deleted", keyrange);
                    ValueAt(Slice(a!.AsArray(), e.Index, e.Index + e.Length), path, Remove);
                    break;
                case DiffOp.Remove:
                    Action("deleted", nextpath);
                    ValueAt(At(), nextpath, Remove);
                    break;
                case DiffOp.Add:
                    Action("added", nextpath);
                    ValueAt(e.Value, nextpath, Add);
                    break;
                case DiffOp.Replace:
                    var aval = At();
                    var typechange = PyValue.TypeOf(aval) != PyValue.TypeOf(e.Value)
                        ? $" (type changed from {PyValue.TypeName(aval, "NotebookNode")} to {PyValue.TypeName(e.Value, "NotebookNode")})"
                        : string.Empty;
                    Action("replaced" + typechange, nextpath);
                    ValueAt(aval, nextpath, Remove);
                    ValueAt(e.Value, nextpath, Add);
                    break;
            }

            Write("\n" + Reset);
        }

        private void PrintStringDiff(string a, IReadOnlyList<DiffEntry> di, string path)
        {
            Action("modified", path);
            var b = di.Count == 1 && di[0].NewText is { } text ? text : a;
            var (ta, tb) = (TrimBase64(a), TrimBase64(b));
            if (ta != a || tb != b)
            {
                if (ta != a)
                {
                    Write($"{Remove}{ta}\n");
                }
                else
                {
                    ValueAt(JsonValue.Create(a), path, Remove);
                }

                if (tb != b)
                {
                    Write($"{Add}{tb}\n");
                }
                else
                {
                    ValueAt(JsonValue.Create(b), path, Add);
                }
            }
            else if (a.Contains('\n', StringComparison.Ordinal) || b.Contains('\n', StringComparison.Ordinal))
            {
                Write(DiffRender(a, b));
            }
            else
            {
                Write($"{Remove}{a}\n");
                Write($"{Add}{b}\n");
            }

            Write("\n" + Reset);
        }

        private static string DiffRender(string a, string b)
        {
            var lines = PyDifflib.UnifiedDiff(PyText.SplitLines(a), PyText.SplitLines(b), lineterm: string.Empty)
                .Select(line => line.Length == 0 ? line : line[0] switch
                {
                    '+' => $"{Add}{line[1..]}{Reset}",
                    '-' => $"{Remove}{line[1..]}{Reset}",
                    ' ' => $"{Keep}{line[1..]}{Reset}",
                    '@' => line,
                    _ => $"{Keep}{line[1..]}{Reset}",
                })
                .Skip(2);
            return string.Join('\n', lines);
        }

        private void Action(string msg, string path) => Write($"{Info}{msg} {path}:{Reset}\n");

        private void Key(string k, string prefix) => Write($"{prefix}{k}:\n");

        private void ValueAt(JsonNode? value, string path, string prefix)
        {
            switch (StarPath(path))
            {
                case "/cells/*":
                    Cell(value!.AsObject(), prefix, forceHeader: true);
                    break;
                case "/cells":
                    foreach (var cell in value!.AsArray())
                    {
                        Cell(cell!.AsObject(), prefix, forceHeader: true);
                    }

                    break;
                case "/cells/*/outputs/*":
                    Output(null, value!.AsObject(), prefix);
                    break;
                case "/cells/*/outputs":
                    foreach (var output in value!.AsArray())
                    {
                        Output(null, output!.AsObject(), prefix);
                    }

                    break;
                case "/cells/*/attachments":
                    Attachments(value!.AsObject(), prefix);
                    break;
                default:
                    Value(value, prefix);
                    break;
            }
        }

        private void Value(JsonNode? value, string prefix)
        {
            if (value is JsonObject dict)
            {
                Dict(dict, [], prefix);
            }
            else if (value is JsonArray { Count: > 0 } list)
            {
                List(list, prefix);
            }
            else
            {
                Multiline(FormatValue(value), prefix);
            }
        }

        private void Item(string k, JsonNode? v, string prefix)
        {
            if (v is JsonObject dict)
            {
                Key(k, prefix);
                Dict(dict, [], prefix + Ind);
            }
            else if (v is JsonArray list)
            {
                Key(k, prefix);
                List(list, prefix + Ind);
            }
            else
            {
                var vstr = FormatValue(v);
                if (vstr.Contains('\n', StringComparison.Ordinal))
                {
                    Key(k, prefix);
                    foreach (var line in PyText.SplitLines(vstr))
                    {
                        Write($"{prefix}{Ind}{line}\n");
                    }
                }
                else
                {
                    Write($"{prefix}{k}: {vstr}\n");
                }
            }
        }

        private void Multiline(string text, string prefix)
        {
            foreach (var line in PyText.SplitLines(text, keepEnds: true))
            {
                Write(prefix + line);
            }

            if (!text.EndsWith('\n'))
            {
                Write("\n");
            }
        }

        private void List(JsonArray list, string prefix)
        {
            // pprint keeps a repr of up to 80 columns on one line; longer ones wrap and so never fit here.
            var listr = PyValue.Repr(list);
            var len = PyText.Length(listr);
            if (len <= 80 && len < MaxWidth - PyText.Length(prefix) && !listr.Contains("\\n", StringComparison.Ordinal))
            {
                Write($"{prefix}{listr}\n");
                return;
            }

            for (var k = 0; k < list.Count; k++)
            {
                Item(string.Create(CultureInfo.InvariantCulture, $"item[{k}]"), list[k], prefix);
            }
        }

        private void Dict(JsonObject dict, HashSet<string> exclude, string prefix)
        {
            foreach (var key in dict.Select(p => p.Key).Where(k => !exclude.Contains(k)).Order(PyText.Comparer))
            {
                Item(key, dict[key], prefix);
            }
        }

        private void Metadata(JsonObject md, HashSet<string> known, string prefix)
        {
            var md1 = new JsonObject();
            var md2 = new JsonObject();
            foreach (var (k, v) in md)
            {
                (known.Contains(k) ? md1 : md2)[k] = v?.DeepClone();
            }

            if (md1.Count > 0)
            {
                Key("metadata (known keys)", prefix);
                Dict(md1, [], prefix + Ind);
            }

            if (md2.Count > 0)
            {
                Key("metadata (unknown keys)", prefix);
                Dict(md2, [], prefix + Ind);
            }
        }

        private void Output(int? i, JsonObject output, string prefix)
        {
            var oprefix = prefix + Ind;
            Key(i is null ? "output" : string.Create(CultureInfo.InvariantCulture, $"output {i}"), prefix);
            foreach (var k in OutputItemKeys)
            {
                var v = output[k];
                if (PyValue.Truthy(v))
                {
                    Item(k, v, oprefix);
                }
            }

            if (output["metadata"] is { } metadata && PyValue.Truthy(metadata))
            {
                Metadata(metadata.AsObject(), new HashSet<string>(StringComparer.Ordinal) { "isolated" }, oprefix);
            }

            var exclude = new HashSet<string>(OutputItemKeys, StringComparer.Ordinal) { "output_type", "metadata", "traceback" };
            Dict(output, exclude, oprefix);
        }

        private void Attachments(JsonObject attachments, string prefix)
        {
            Key("attachments", prefix);
            foreach (var name in attachments.Select(p => p.Key).Order(PyText.Comparer))
            {
                Item(name, attachments[name], prefix + Ind);
            }
        }

        private void Cell(JsonObject cell, string prefix, bool forceHeader)
        {
            var keyPrefix = prefix + Ind;
            var called = false;
            void Header()
            {
                if (!called)
                {
                    var type = cell["cell_type"];
                    Key($"{(PyValue.IsStr(type) ? PyValue.Str(type) : PyValue.Repr(type))} cell", prefix);
                    called = true;
                }
            }

            if (forceHeader)
            {
                Header();
            }

            // id: dropped before diffing.
            if (PyValue.Truthy(cell["execution_count"]))
            {
                Header();
                Item("execution_count", cell["execution_count"], keyPrefix);
            }

            if (cell["metadata"] is { } metadata && PyValue.Truthy(metadata))
            {
                Header();
                Metadata(metadata.AsObject(), KnownCellMetadataKeys, keyPrefix);
            }

            if (PyValue.Truthy(cell["source"]))
            {
                Header();
                Key("source", keyPrefix);
                Multiline(FormatSource(cell["source"]), keyPrefix + Ind);
            }

            if (cell["attachments"] is { } attachments && PyValue.Truthy(attachments))
            {
                Header();
                Attachments(attachments.AsObject(), keyPrefix);
            }

            if (cell["outputs"] is JsonArray { Count: > 0 } outputs)
            {
                Header();
                Key("outputs", keyPrefix);
                for (var i = 0; i < outputs.Count; i++)
                {
                    Output(i, outputs[i]!.AsObject(), keyPrefix + Ind);
                }
            }

            if (cell.Any(p => !CellExcludeKeys.Contains(p.Key)))
            {
                Header();
                Dict(cell, CellExcludeKeys, keyPrefix);
            }
        }

        private static string FormatSource(JsonNode? source) => PyValue.IsStr(source) ? PyValue.Str(source) : Text(source);
    }
}
