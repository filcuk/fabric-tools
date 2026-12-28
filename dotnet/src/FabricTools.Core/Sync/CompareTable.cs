using System.Text;
using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools.Sync;

/// <summary>Aligned compare summary (REMOTE LOCAL STATUS TARGET), then errors / notes / diffs (mirrors <c>compare_print.py</c>).</summary>
public static class CompareTable
{
    private const string ColumnGap = "  ";
    private static readonly string[] Headers = ["REMOTE", "LOCAL", "STATUS", "TARGET"];

    /// <summary>STATUS token: <c>error</c>, <c>identical</c> or <c>differences</c>.</summary>
    public static string Status(CompareResult result) =>
        !string.IsNullOrEmpty(result.Error) || !result.Ok ? "error"
        : result.Identical ? "identical"
        : "differences";

    public static Style? StatusStyle(string status) => status switch
    {
        "identical" => Palette.Ok,
        "differences" => Palette.Warn,
        "error" => Palette.Error,
        _ => (Style?)null,
    };

    public static string[] RowCells(CompareResult result) =>
    [
        string.IsNullOrEmpty(result.RemoteName) ? "-" : result.RemoteName,
        string.IsNullOrEmpty(result.LocalName) ? "-" : result.LocalName,
        Status(result),
        string.IsNullOrEmpty(result.TargetRef) ? "-" : result.TargetRef,
    ];

    /// <summary>Plain aligned table (header + rows) for tests.</summary>
    public static string Format(IReadOnlyList<CompareResult> results)
    {
        if (results.Count == 0)
        {
            return string.Empty;
        }

        var rows = results.Select(RowCells).ToList();
        var widths = ColumnWidths(rows);
        var lines = new List<string> { string.Join(ColumnGap, Pad(Headers, widths)) };
        lines.AddRange(rows.Select(row => string.Join(ColumnGap, Pad(row, widths))));
        return string.Join('\n', lines);
    }

    /// <summary>Print the summary table, then each result's error panel, dim notes and diff text.</summary>
    public static void Print(IReadOnlyList<CompareResult> results)
    {
        if (results.Count == 0)
        {
            return;
        }

        var rows = results.Select(RowCells).ToList();
        var widths = ColumnWidths(rows);
        Echo.Markup(Line(Pad(Headers, widths), (_, _) => Palette.Header));
        foreach (var row in rows)
        {
            Echo.Markup(Line(Pad(row, widths), (index, _) => index switch
            {
                2 => StatusStyle(row[2]),
                3 => Palette.Dim,
                _ => null,
            }));
        }

        if (HasDetails(results))
        {
            Echo.Line(string.Empty);
        }

        foreach (var result in results)
        {
            if (!string.IsNullOrEmpty(result.Error))
            {
                Panels.Error(result.Error);
            }

            foreach (var message in result.Messages ?? [])
            {
                Echo.Line(message, Palette.Dim);
            }

            if (!string.IsNullOrEmpty(result.Error))
            {
                continue;
            }

            if (!result.Identical && !string.IsNullOrEmpty(result.DiffText))
            {
                Echo.Line(result.DiffText.TrimEnd());
            }
        }
    }

    private static bool HasDetails(IReadOnlyList<CompareResult> results) =>
        results.Any(r => !string.IsNullOrEmpty(r.Error)
            || r.Messages is { Count: > 0 }
            || (!r.Identical && !string.IsNullOrEmpty(r.DiffText)));

    private static string Line(string[] cells, Func<int, string, Style?> styleOf)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(ColumnGap);
            }

            var escaped = Markup.Escape(cells[i]);
            sb.Append(styleOf(i, cells[i]) is { } style ? $"[{style.ToMarkup()}]{escaped}[/]" : escaped);
        }

        return sb.ToString();
    }

    private static int[] ColumnWidths(IEnumerable<string[]> rows)
    {
        var widths = Headers.Select(h => h.Length).ToArray();
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Length; i++)
            {
                widths[i] = Math.Max(widths[i], row[i].Length);
            }
        }

        return widths;
    }

    private static string[] Pad(IReadOnlyList<string> cells, int[] widths) =>
        [.. cells.Select((cell, i) => cell.PadRight(widths[i]))];
}
