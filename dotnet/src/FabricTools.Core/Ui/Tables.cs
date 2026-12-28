using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>Aligned list tables on stdout (see DESIGN.md).</summary>
public static class Tables
{
    /// <summary>Space between columns.</summary>
    public const string Gap = "  ";

    /// <summary>
    /// Header row, then aligned rows, never wrapped, so piped output keeps one item per line. The first column is primary and
    /// the rest dim unless <paramref name="style"/> (row, column) says otherwise.
    /// </summary>
    public static void Print(IReadOnlyList<string> headers, IReadOnlyList<string[]> rows, Func<string[], int, Style?>? style = null)
    {
        style ??= DefaultStyle;
        var widths = headers.Select((header, i) => rows.Select(row => row[i].Length).Append(header.Length).Max()).ToArray();
        string Row(IReadOnlyList<string> cells, Func<int, Style?> cellStyle) =>
            string.Join(Gap, cells.Select((cell, i) => Styled(cell.PadRight(widths[i]), cellStyle(i))));

        Echo.Markup(Row(headers, _ => Palette.Header));
        foreach (var row in rows)
        {
            Echo.Markup(Row(row, i => style(row, i)));
        }
    }

    public static Style? DefaultStyle(string[] row, int column) => column == 0 ? (Style?)null : Palette.Dim;

    /// <summary>Escaped markup for one cell.</summary>
    public static string Styled(string text, Style? style) =>
        style is null ? Markup.Escape(text) : $"[{style.Value.ToMarkup()}]{Markup.Escape(text)}[/]";
}
