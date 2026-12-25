using System.Text.RegularExpressions;
using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>
/// Click-style <c>echo</c> / <c>secho</c>: one unwrapped line on stdout (or stderr). Styles and raw
/// ANSI codes are kept only when the console supports colour, like Click's strip-when-not-a-tty.
/// </summary>
public static partial class Echo
{
    /// <summary>Render width that never wraps (Click echo / Rich <c>soft_wrap=True</c>).</summary>
    public const int UnwrappedWidth = 32767;

    /// <summary>
    /// Write <paramref name="text"/> and a newline, styled with <paramref name="style"/> when colour is on. Embedded
    /// line breaks use the writer's newline, like Click echo to a text-mode stream (CRLF on Windows).
    /// </summary>
    public static void Line(string text, Style? style = null, bool err = false)
    {
        var console = err ? Consoles.Err : Consoles.Out;
        var writer = console.Profile.Out.Writer;
        var rendered = !SupportsColor(console) ? StripAnsi(text)
            : style is null ? text
            : AnsiText.Render(new Text(text, style), console, width: UnwrappedWidth);
        writer.WriteLine(TextModeNewlines(rendered, writer));
        writer.Flush();
    }

    /// <summary>Write pre-built Spectre markup as one unwrapped line (to <paramref name="console"/> when given).</summary>
    public static void Markup(string markup, bool err = false, IAnsiConsole? console = null)
    {
        console ??= err ? Consoles.Err : Consoles.Out;
        var writer = console.Profile.Out.Writer;
        writer.WriteLine(TextModeNewlines(AnsiText.Render(new Spectre.Console.Markup(markup), console, width: UnwrappedWidth), writer));
        writer.Flush();
    }

    private static string TextModeNewlines(string text, TextWriter writer) =>
        writer.NewLine == "\n" || !text.Contains('\n', StringComparison.Ordinal)
            ? text
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", writer.NewLine, StringComparison.Ordinal);

    /// <summary>Remove ANSI CSI sequences (Click's <c>strip_ansi</c>).</summary>
    public static string StripAnsi(string text) => AnsiPattern().Replace(text, string.Empty);

    private static bool SupportsColor(IAnsiConsole console) =>
        console.Profile.Capabilities.Ansi && console.Profile.Capabilities.ColorSystem != ColorSystem.NoColors;

    [GeneratedRegex(@"\x1b\[[;?0-9]*[a-zA-Z]")]
    private static partial Regex AnsiPattern();
}
