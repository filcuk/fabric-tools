using Spectre.Console;
using Spectre.Console.Rendering;

namespace FabricTools.Ui;

/// <summary>Render Spectre renderables to strings matching a target console's capabilities.</summary>
public static class AnsiText
{
    /// <summary>
    /// Render <paramref name="renderable"/> as text for <paramref name="target"/>: ANSI codes when the
    /// target supports them, plain otherwise. Trailing line breaks are removed.
    /// </summary>
    public static string Render(IRenderable renderable, IAnsiConsole target, int? width = null)
    {
        var writer = new StringWriter();
        var ansi = target.Profile.Capabilities.Ansi && target.Profile.Capabilities.ColorSystem != ColorSystem.NoColors;
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = ansi ? AnsiSupport.Yes : AnsiSupport.No,
            ColorSystem = ansi ? (ColorSystemSupport)target.Profile.Capabilities.ColorSystem : ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(writer),
        });
        console.Profile.Width = width ?? target.Profile.Width;
        console.Profile.Capabilities.Unicode = target.Profile.Capabilities.Unicode;
        console.Write(renderable);
        return writer.ToString().TrimEnd('\r', '\n');
    }
}
