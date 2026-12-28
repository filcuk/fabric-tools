using System.Text;
using System.Text.RegularExpressions;
using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools.Cli.Help;

/// <summary>
/// Help-text highlighting (Typer's Rich help highlighter as themed in <c>colours.py</c>): long options magenta, short
/// aliases pink, <c>&lt;placeholders&gt;</c> and <c>Power BI</c> bright yellow, <c>Fabric</c> teal, plus explicit
/// <c>[metavar]…[/metavar]</c> spans from <see cref="Metavar"/>.
/// </summary>
internal static partial class HelpProse
{
    private const string MetavarOpen = "[metavar]";
    private const string MetavarClose = "[/metavar]";

    private static readonly (Regex Pattern, Style Style)[] Highlights =
    [
        (LongOption(), Palette.Option),
        (ShortOption(), Palette.OptionAlias),
        (Placeholder(), Palette.Metavar),
        (PowerBi(), Palette.Metavar),
        (FabricWord(), Palette.PanelFabric),
    ];

    /// <summary>Mark <paramref name="token"/> as an intentional help metavar (selector shapes like <c>workspace:*</c>).</summary>
    public static string Metavar(string token) => MetavarOpen + token + MetavarClose;

    /// <summary>Help text without metavar tags.</summary>
    public static string Plain(string text) => text.Replace(MetavarOpen, string.Empty, StringComparison.Ordinal)
        .Replace(MetavarClose, string.Empty, StringComparison.Ordinal);

    /// <summary>Spectre markup for <paramref name="text"/>; <paramref name="baseStyle"/> applies to unhighlighted runs.</summary>
    public static string ToMarkup(string text, Style? baseStyle = null)
    {
        var plain = new StringBuilder();
        var styles = new List<Style?>();
        var index = 0;
        while (index < text.Length)
        {
            var open = text.IndexOf(MetavarOpen, index, StringComparison.Ordinal);
            var close = open < 0 ? -1 : text.IndexOf(MetavarClose, open + MetavarOpen.Length, StringComparison.Ordinal);
            if (open < 0 || close < 0)
            {
                Append(text[index..], null);
                break;
            }

            Append(text[index..open], null);
            Append(text[(open + MetavarOpen.Length)..close], Palette.Metavar);
            index = close + MetavarClose.Length;
        }

        var value = plain.ToString();
        var highlighted = styles.ToArray();
        foreach (var (pattern, style) in Highlights)
        {
            foreach (Match match in pattern.Matches(value))
            {
                for (var i = match.Index; i < match.Index + match.Length; i++)
                {
                    highlighted[i] = style;
                }
            }
        }

        return Render(value, highlighted, baseStyle);

        void Append(string segment, Style? style)
        {
            plain.Append(segment);
            styles.AddRange(Enumerable.Repeat(style, segment.Length));
        }
    }

    private static string Render(string text, Style?[] styles, Style? baseStyle)
    {
        var sb = new StringBuilder();
        var start = 0;
        while (start < text.Length)
        {
            var style = styles[start];
            var end = start + 1;
            while (end < text.Length && Equals(styles[end], style))
            {
                end++;
            }

            var escaped = Markup.Escape(text[start..end]);
            var effective = style ?? baseStyle;
            sb.Append(effective is { } applied ? $"[{applied.ToMarkup()}]{escaped}[/]" : escaped);
            start = end;
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"\-\-[\w\-]+")]
    private static partial Regex LongOption();

    [GeneratedRegex(@"(?<![\w\-])\-[a-zA-Z0-9]+(?![\w\-])")]
    private static partial Regex ShortOption();

    [GeneratedRegex(@"\<[^\>]+\>")]
    private static partial Regex Placeholder();

    [GeneratedRegex("Power BI")]
    private static partial Regex PowerBi();

    [GeneratedRegex(@"\bFabric\b")]
    private static partial Regex FabricWord();
}
