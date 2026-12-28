using FabricTools.Interactive;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Tom;
using FabricTools.Ui;

namespace FabricTools.Cli;

/// <summary><c>--interactive</c> / <c>-i</c> and double-click launch.</summary>
internal static class InteractiveMode
{
    /// <summary>Test hook: replaces the terminal wizard.</summary>
    internal static Func<int>? RunOverride { get; set; }

    public static int Run()
    {
        if (RunOverride is { } run)
        {
            return run();
        }

        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Panels.Error("Interactive mode needs a terminal. Run it in Windows Terminal or PowerShell without redirecting input or output.");
            return ExitCodes.User;
        }

        return new Wizard(
            new ConsoleWizardPrompts(),
            (kind, request, options) => KindRunners.Run(kind, request, options),
            request => SemanticModelRoleSync.RunSemanticModelRoleCommand(request, new TomRoleClient()),
            request => SemanticModelRoleFileSync.RunRoleFileCommand(request, new TomRoleClient())).Run();
    }
}
