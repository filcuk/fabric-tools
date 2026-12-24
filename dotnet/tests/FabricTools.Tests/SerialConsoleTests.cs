using FabricTools.Ui;
using Spectre.Console.Testing;

namespace FabricTools.Tests;

/// <summary>Tests that swap process-wide consoles / hooks; never run in parallel with each other.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialConsoleTests
{
    public const string Name = "Console";
}

/// <summary>Swaps <see cref="Consoles"/> and status / prompt hooks for one test, restoring on dispose.</summary>
public sealed class ConsoleScope : IDisposable
{
    public ConsoleScope(string? input = null, bool live = false)
    {
        Out = new TestConsole();
        Out.Profile.Width = 200;
        Err = new TestConsole();
        Err.Profile.Width = 80;
        Consoles.Out = Out;
        Consoles.Err = Err;
        if (input is not null)
        {
            Prompts.InputOverride = new StringReader(input);
        }

        if (live)
        {
            Live = new StringWriter();
            ActivityStatus.LiveWriterOverride = Live;
            ActivityStatus.Animate = false;
        }
    }

    public TestConsole Out { get; }

    public TestConsole Err { get; }

    public StringWriter? Live { get; }

    public void Dispose()
    {
        Consoles.Reset();
        Prompts.InputOverride = null;
        ActivityStatus.LiveWriterOverride = null;
        ActivityStatus.Animate = true;
    }
}
