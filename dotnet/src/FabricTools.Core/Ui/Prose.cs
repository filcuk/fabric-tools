using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>
/// Panel / hint prose highlighting (mirrors <c>highlight_cli_prose</c>): options magenta,
/// aliases bright magenta, <c>fabric-tools …</c> invocations cyan, <c>&lt;placeholders&gt;</c>
/// bright yellow. Message strings stay plain; never embed markup in them.
/// </summary>
public static class Prose
{
    /// <summary>
    /// Words that may follow <c>fabric-tools</c> in a suggested invocation. Explicit so prose
    /// like "fabric-tools is not found" does not turn cyan past the program name.
    /// </summary>
    public static readonly IReadOnlySet<string> CliCommandWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "add", "banner", "clean", "color", "compare", "dataflow", "dataflow-gen1", "debug",
        "delete", "deploy", "download", "env", "environment", "get", "inspect", "install",
        "item", "list", "manifest", "member", "member-add", "member-remove", "move", "notebook",
        "org-app", "pack", "paginated-report", "pipeline", "refresh", "remove", "report", "role",
        "run", "semantic-model", "set", "setup", "spinner", "status", "udf", "uninstall", "unset",
        "update", "variable-library", "workspace", "xmla-roles",
    };

    private static readonly (Regex Pattern, Style Style)[] Highlights = BuildHighlights();

    private static (Regex, Style)[] BuildHighlights()
    {
        var words = string.Join(
            "|",
            CliCommandWords.OrderByDescending(w => w.Length).ThenBy(w => w, StringComparer.Ordinal).Select(Regex.Escape));
        return
        [
            (new Regex($@"(?<![\w\-])fabric-tools(?:\s+(?:{words}))*(?![\w\-])", RegexOptions.Compiled), Palette.Id),
            (new Regex(@"(?<![\w\-])\-\-[a-zA-Z0-9][\w\-]*", RegexOptions.Compiled), Palette.Option),
            (new Regex(@"(?<![\w\-])\-[a-zA-Z][a-zA-Z0-9]*(?![\w\-])", RegexOptions.Compiled), Palette.OptionAlias),
            (new Regex(@"<[^<>\s][^<>]*>", RegexOptions.Compiled), Palette.Metavar),
        ];
    }

    // Click quotes names with {name!r}: No such command 'x'. / Did you mean 'a', 'b'? / Missing option '--role' / '-r'.
    private static readonly Regex UsageCommandClause = new(@"(No such command |Did you mean )((?:'[\w\-]+'(?:, )?)+)", RegexOptions.Compiled);
    private static readonly Regex QuotedWord = new(@"'([\w\-]+)'", RegexOptions.Compiled);
    private static readonly Regex QuotedOption = new(@"'(\-{1,2}[a-zA-Z0-9][\w\-]*)'", RegexOptions.Compiled);

    /// <summary>Return Spectre markup for <paramref name="message"/> with CLI prose highlighting.</summary>
    public static string Highlight(string message) => Highlight(message, []);

    /// <summary>
    /// Usage-error body: drop quotes around command and option names (values keep theirs),
    /// highlight like prose, and colour the named commands cyan. Returns markup.
    /// </summary>
    public static string FormatUsageErrorMessage(string message)
    {
        var commands = new List<string>();
        var plain = UsageCommandClause.Replace(message, match =>
        {
            var names = QuotedWord.Matches(match.Groups[2].Value).Select(m => m.Groups[1].Value);
            commands.AddRange(names.Where(n => !n.StartsWith('-')));
            return match.Groups[1].Value + QuotedWord.Replace(match.Groups[2].Value, "$1");
        });
        plain = QuotedOption.Replace(plain, "$1");
        var extra = commands.Distinct(StringComparer.Ordinal)
            .Select(name => (new Regex($@"(?<![\w\-]){Regex.Escape(name)}(?![\w\-])"), Palette.Id));
        return Highlight(plain, extra);
    }

    /// <summary>Plain text of a markup string (for assertions and non-ANSI sinks).</summary>
    public static string StripMarkup(string markup) => Markup.Remove(markup);

    /// <summary>Print a primary-text hint line with prose highlighting (e.g. setup "then run: fabric-tools --help").</summary>
    public static void EchoHint(string message, IAnsiConsole? console = null)
    {
        // Rich Console(soft_wrap=True): never wrap at the terminal width.
        Echo.Markup(Highlight(message), console: console ?? Consoles.Out);
    }

    /// <summary>
    /// <paramref name="message"/> highlighted as a string with ANSI codes, for raw prompts.
    /// Plain text when the target console has no colour (redirected or <c>NO_COLOR</c>). Never wrapped, like Rich
    /// <c>soft_wrap=True</c>.
    /// </summary>
    public static string RenderAnsi(string message, IAnsiConsole console) =>
        AnsiText.Render(new Markup(Highlight(message)), console, width: Echo.UnwrappedWidth);

    private static string Highlight(string message, IEnumerable<(Regex Pattern, Style Style)> extra)
    {
        // Later patterns win on overlap, like successive Rich highlight_regex calls.
        var styles = new Style?[message.Length];
        foreach (var (pattern, style) in Highlights.Concat(extra))
        {
            foreach (Match match in pattern.Matches(message))
            {
                for (var i = match.Index; i < match.Index + match.Length; i++)
                {
                    styles[i] = style;
                }
            }
        }

        return ToMarkup(message, styles);
    }

    internal static string ToMarkup(string text, Style?[] styles)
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

            var segment = Markup.Escape(text[start..end]);
            sb.Append(style is { } s ? $"[{s.ToMarkup()}]{segment}[/]" : segment);
            start = end;
        }

        return sb.ToString();
    }
}
