using FabricTools.Clients;
using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>Raised when the user declines or interrupts a confirmation prompt.</summary>
public sealed class ConfirmationAbortedException(string message = Panels.AbortMessage) : Exception(message);

/// <summary>Yes/no prompts (mirrors the generic part of <c>fabric_tools.confirm</c>).</summary>
public static class Prompts
{
    /// <summary>Test hook: input source (defaults to <see cref="Console.In"/>).</summary>
    internal static TextReader? InputOverride { get; set; }

    /// <summary>
    /// Click-style confirm: <c>message [y/N]: </c>. Accepts y/yes/n/no (any case), empty → default,
    /// anything else → <c>Error: invalid input</c> and ask again. Decline and Ctrl+C/EOF both return
    /// <c>false</c>; an interrupt finishes the prompt line first. Options and <c>fabric-tools …</c>
    /// invocations in <paramref name="message"/> are highlighted. Stops any active spinner.
    /// </summary>
    public static bool Confirm(string message, bool defaultValue = false, bool err = false)
    {
        ActivityStatus.Clear();
        var console = err ? Consoles.Err : Consoles.Out;
        var suffix = defaultValue ? " [Y/n]: " : " [y/N]: ";
        var prompt = Prose.RenderAnsi(message, console) + suffix;

        while (true)
        {
            console.Profile.Out.Writer.Write(prompt);
            console.Profile.Out.Writer.Flush();
            var line = ReadLine();
            if (line is null)
            {
                FinishPromptLine(console);
                return false;
            }

            switch (line.Trim().ToLowerInvariant())
            {
                case "y" or "yes":
                    return true;
                case "n" or "no":
                    return false;
                case "":
                    return defaultValue;
                default:
                    console.Profile.Out.Writer.WriteLine("Error: invalid input");
                    break;
            }
        }
    }

    /// <summary>
    /// Prompt unless <paramref name="silent"/>; throw <see cref="ConfirmationAbortedException"/> on decline or interrupt.
    /// When <paramref name="remote"/> and <c>FABRIC_TOOLS_ENDPOINT</c> is active, the prompt starts with a line naming the
    /// local endpoint (pass <c>remote: false</c> for local-only prompts such as manifest delete or setup).
    /// </summary>
    public static void ConfirmOrAbort(string message, bool silent, bool remote = true, Func<string, string?>? getEnv = null)
    {
        if (silent)
        {
            return;
        }

        if (remote && ServiceEndpoints.TryResolve(getEnv)?.ConfirmNote is { } note)
        {
            message = $"{note}\n{message}";
        }

        if (!Confirm(message))
        {
            throw new ConfirmationAbortedException();
        }
    }

    /// <summary>Advance past a mid-line prompt after Ctrl+C / EOF so following panels do not glue to <c>[y/N]:</c>.</summary>
    public static void FinishPromptLine(IAnsiConsole? console = null)
    {
        try
        {
            var writer = (console ?? Consoles.Out).Profile.Out.Writer;
            writer.WriteLine();
            writer.Flush();
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Read one line; Ctrl+C and EOF both yield <c>null</c> instead of killing the process.</summary>
    private static string? ReadLine()
    {
        if (InputOverride is { } reader)
        {
            return reader.ReadLine();
        }

        var interrupted = false;
        void OnCancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            interrupted = true;
        }

        Console.CancelKeyPress += OnCancel;
        try
        {
            var line = Console.In.ReadLine();
            return interrupted ? null : line;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
        }
    }
}
