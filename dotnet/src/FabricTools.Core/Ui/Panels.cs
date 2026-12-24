using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>
/// Command-level Error / Warning / Info / Success panels on stderr (see DESIGN.md).
/// Bodies are plain strings highlighted with <see cref="Prose.Highlight"/>.
/// </summary>
public static class Panels
{
    /// <summary>Default Warning body (mirrors <c>CONFIRM_ABORT_MESSAGE</c>).</summary>
    public const string AbortMessage = "Aborted by user.";

    public static void Error(string? message) => Print(message, Palette.Error, "Error", "Operation failed.");

    public static void Warn(string? message) => Print(message, Palette.Warn, "Warning", AbortMessage);

    public static void Info(string? message) => Print(message, Palette.Info, "Info", "Info.");

    public static void Success(string? message) => Print(message, Palette.Ok, "Success", "Success.");

    /// <summary>One example of each panel (<c>debug banner</c>).</summary>
    public static void PrintSwatch()
    {
        Error("Example error.");
        Warn("Example warning.");
        Info("Example info.");
        Success("Example success.");
    }

    /// <summary>Build a role panel without printing (usage errors target a caller-chosen console).</summary>
    public static Panel Build(string? message, Style border, string title, string emptyDefault)
    {
        var body = string.IsNullOrWhiteSpace(message) ? emptyDefault : message.Trim();
        return new Panel(new Markup(Prose.Highlight(body)))
        {
            Border = BoxBorder.Rounded,
            BorderStyle = border,
            Header = new PanelHeader($"[{border.ToMarkup()}] {title} [/]", Justify.Left),
            Expand = true,
        };
    }

    private static void Print(string? message, Style border, string title, string emptyDefault)
    {
        ActivityStatus.Clear();
        Consoles.Err.Write(Build(message, border, title, emptyDefault));
    }
}
