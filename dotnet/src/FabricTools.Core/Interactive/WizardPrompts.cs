using System.Text;
using FabricTools.Sync;
using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools.Interactive;

/// <summary>One line of a selection; <paramref name="Shortcut"/> moves the pointer to it.</summary>
public sealed record WizardChoice(string Title, string Value, char Shortcut);

/// <summary>The user asked for the previous step (Esc, or ← Back).</summary>
public sealed class WizardBackException : Exception;

/// <summary>Raw wizard questions. Null means back; Ctrl+C throws <see cref="SyncExitException"/> after the Warning panel.</summary>
public interface IWizardPrompts
{
    string? Choose(string message, IReadOnlyList<WizardChoice> choices, string defaultValue, string instruction);

    string? Enter(string message, bool allowBack);
}

/// <summary>
/// Keyboard prompts on the terminal, redrawn in place with the cursor. <paramref name="readKey"/> and <paramref name="width"/>
/// are test hooks.
/// </summary>
public sealed class ConsoleWizardPrompts(Func<ConsoleKeyInfo>? readKey = null, Func<int>? width = null) : IWizardPrompts
{
    private const string Esc = "\u001b[";
    private const string EraseBelow = Esc + "0J";

    private static TextWriter Writer => Consoles.Out.Profile.Out.Writer;

    private int Width => Math.Max(20, width?.Invoke() ?? Consoles.Out.Profile.Width);

    public string? Choose(string message, IReadOnlyList<WizardChoice> choices, string defaultValue, string instruction)
    {
        var pointer = Math.Max(0, choices.ToList().FindIndex(c => c.Value == defaultValue));
        var allowBack = choices.Any(c => c.Value == Wizard.BackValue);
        var question = Question(message);
        var questionRows = Rows(2 + message.Length + 1 + instruction.Length);
        var drawn = false;
        Writer.Write(Esc + "?25l");
        try
        {
            while (true)
            {
                if (drawn)
                {
                    Writer.Write($"\r{Esc}{questionRows + choices.Count - 1}A{EraseBelow}");
                }

                var lines = choices.Select((choice, i) =>
                {
                    var text = $"{(i == pointer ? "»" : " ")} {choice.Shortcut}) {choice.Title}";
                    text = text.Length < Width - 3 ? text : text[..(Width - 4)] + "…";
                    return "   " + (i == pointer ? Styled(text, Palette.Id) : Markup.Escape(text));
                });
                WriteMarkup($"{question} {Styled(instruction, Palette.Dim)}\n{string.Join('\n', lines)}");
                drawn = true;

                var key = Read();
                switch (key.Key)
                {
                    case ConsoleKey.UpArrow:
                        pointer = (pointer + choices.Count - 1) % choices.Count;
                        break;
                    case ConsoleKey.DownArrow:
                        pointer = (pointer + 1) % choices.Count;
                        break;
                    case ConsoleKey.Home:
                        pointer = 0;
                        break;
                    case ConsoleKey.End:
                        pointer = choices.Count - 1;
                        break;
                    case ConsoleKey.Escape when allowBack:
                        return null;
                    case ConsoleKey.Enter:
                        var picked = choices[pointer];
                        Writer.Write($"\r{Esc}{questionRows + choices.Count - 1}A{EraseBelow}");
                        WriteMarkup($"{question} {Styled(picked.Title, Palette.Id)}");
                        return picked.Value == Wizard.BackValue ? null : picked.Value;
                    default:
                        var index = choices.ToList().FindIndex(c => c.Shortcut == char.ToLowerInvariant(key.KeyChar));
                        pointer = index >= 0 ? index : pointer;
                        break;
                }
            }
        }
        finally
        {
            Writer.Write(Esc + "?25h");
            Writer.WriteLine();
            Writer.Flush();
        }
    }

    public string? Enter(string message, bool allowBack)
    {
        var instruction = allowBack ? "(Esc back) " : string.Empty;
        var prefix = $"{Question(message)} {Styled(instruction, Palette.Dim)}";
        var prefixLength = 2 + message.Length + 1 + instruction.Length;
        var text = new StringBuilder();
        var cursor = 0;
        var cursorRow = 0;
        var ended = false;
        try
        {
            while (true)
            {
                // The trailing space gives the cursor a cell of its own when the text ends exactly at the right edge.
                Writer.Write("\r" + (cursorRow > 0 ? $"{Esc}{cursorRow}A" : string.Empty) + EraseBelow);
                WriteMarkup(prefix + Markup.Escape(text.ToString()) + " ");
                var lastRow = Rows(prefixLength + text.Length + 1) - 1;
                cursorRow = (prefixLength + cursor) / Width;
                Writer.Write((lastRow > cursorRow ? $"{Esc}{lastRow - cursorRow}A" : string.Empty) + $"{Esc}{((prefixLength + cursor) % Width) + 1}G");
                Writer.Flush();

                var key = Read();
                switch (key.Key)
                {
                    case ConsoleKey.Enter:
                        Writer.Write(lastRow > cursorRow ? $"{Esc}{lastRow - cursorRow}B" : string.Empty);
                        ended = true;
                        Writer.WriteLine();
                        return text.ToString();
                    case ConsoleKey.Escape:
                        if (allowBack)
                        {
                            return null;
                        }

                        break;
                    case ConsoleKey.LeftArrow:
                        cursor = Math.Max(0, cursor - 1);
                        break;
                    case ConsoleKey.RightArrow:
                        cursor = Math.Min(text.Length, cursor + 1);
                        break;
                    case ConsoleKey.Home:
                        cursor = 0;
                        break;
                    case ConsoleKey.End:
                        cursor = text.Length;
                        break;
                    case ConsoleKey.Backspace when cursor > 0:
                        text.Remove(--cursor, 1);
                        break;
                    case ConsoleKey.Delete when cursor < text.Length:
                        text.Remove(cursor, 1);
                        break;
                    default:
                        if (!char.IsControl(key.KeyChar))
                        {
                            text.Insert(cursor++, key.KeyChar);
                        }

                        break;
                }
            }
        }
        finally
        {
            if (!ended)
            {
                Writer.WriteLine();
            }

            Writer.Flush();
        }
    }

    private ConsoleKeyInfo Read()
    {
        Writer.Flush();
        var key = readKey?.Invoke() ?? ReadConsoleKey();
        if (key is { Key: ConsoleKey.C, Modifiers: ConsoleModifiers.Control })
        {
            Writer.WriteLine();
            Writer.Flush();
            throw SyncCommon.ExitUserAbort();
        }

        return key;
    }

    /// <summary>Ctrl+C arrives as a key, so the cursor is restored before leaving.</summary>
    private static ConsoleKeyInfo ReadConsoleKey()
    {
        var before = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            return Console.ReadKey(intercept: true);
        }
        finally
        {
            Console.TreatControlCAsInput = before;
        }
    }

    private int Rows(int cells) => Math.Max(1, (cells + Width - 1) / Width);

    private static string Question(string message) => $"{Styled("?", Palette.Dim)} {Markup.Escape(message)}";

    private static string Styled(string text, Style style) => text.Length == 0 ? text : $"[{style.ToMarkup()}]{Markup.Escape(text)}[/]";

    private static void WriteMarkup(string markup) =>
        Writer.Write(AnsiText.Render(new Markup(markup), Consoles.Out, width: Echo.UnwrappedWidth));
}
