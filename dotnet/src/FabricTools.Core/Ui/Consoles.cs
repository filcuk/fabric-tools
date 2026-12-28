using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>
/// Shared stdout / stderr consoles. Results go to stdout; panels, spinners and
/// prompts go to stderr. Tests may swap either console.
/// </summary>
public static class Consoles
{
    private static readonly Lazy<IAnsiConsole> ProcessOutLazy =
        new(() => AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Out) }));

    private static readonly Lazy<IAnsiConsole> ProcessErrLazy =
        new(() => AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Error) }));

    private static IAnsiConsole? _out;
    private static IAnsiConsole? _err;

    /// <summary>Console bound to the real process stdout.</summary>
    public static IAnsiConsole ProcessOut => ProcessOutLazy.Value;

    /// <summary>Console bound to the real process stderr.</summary>
    public static IAnsiConsole ProcessErr => ProcessErrLazy.Value;

    public static IAnsiConsole Out
    {
        get => _out ?? ProcessOut;
        set => _out = value;
    }

    public static IAnsiConsole Err
    {
        get => _err ?? ProcessErr;
        set => _err = value;
    }

    /// <summary>Drop overrides so the process consoles are used again.</summary>
    public static void Reset()
    {
        _out = null;
        _err = null;
    }
}
