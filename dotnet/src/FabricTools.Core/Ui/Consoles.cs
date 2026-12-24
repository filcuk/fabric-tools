using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>
/// Shared stdout / stderr consoles. Results go to stdout; panels, spinners and
/// prompts go to stderr. Tests may swap either console.
/// </summary>
public static class Consoles
{
    private static IAnsiConsole? _out;
    private static IAnsiConsole? _err;

    public static IAnsiConsole Out
    {
        get => _out ??= AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Out) });
        set => _out = value;
    }

    public static IAnsiConsole Err
    {
        get => _err ??= AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Error) });
        set => _err = value;
    }

    /// <summary>Drop overrides so the next access recreates the process consoles.</summary>
    public static void Reset()
    {
        _out = null;
        _err = null;
    }
}
