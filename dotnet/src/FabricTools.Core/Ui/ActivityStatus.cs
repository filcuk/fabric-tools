using Spectre.Console;
using Spectre.Console.Rendering;

namespace FabricTools.Ui;

/// <summary>
/// Transient activity status on stderr for long-running work (mirrors <c>fabric_tools.status</c>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Terminal: green dots spinner with primary text, redrawn in place (<see cref="LiveSpinner"/>).</item>
/// <item>Not a terminal: each distinct message is printed once, as plain text.</item>
/// <item>Nested <see cref="Busy(string)"/> rewrites the active spinner and restores the parent message on dispose.</item>
/// <item><see cref="Clear"/> stops the spinner (before prompts / panels); later updates are no-ops
/// until the outer scope ends.</item>
/// </list>
/// </remarks>
public static class ActivityStatus
{
    /// <summary>Prefix used while Azure auth is in progress.</summary>
    public const string AuthStatusPrefix = "auth: authenticating";

    private static readonly AsyncLocal<Handle?> Active = new();
    private static readonly AsyncLocal<string?> Message = new();

    /// <summary>Test hook: force live rendering to this writer (otherwise real stderr when it is a terminal).</summary>
    internal static TextWriter? LiveWriterOverride { get; set; }

    /// <summary>Test hook: disable the frame timer so output is deterministic.</summary>
    internal static bool Animate { get; set; } = true;

    private sealed class Handle(LiveSpinner spinner)
    {
        public LiveSpinner Spinner { get; } = spinner;

        public IRenderable? Aside { get; private set; }

        public void Update(string text)
        {
            if (!Spinner.Stopped)
            {
                Spinner.Update(text);
            }
        }

        public void SetAside(IRenderable? renderable)
        {
            Aside = renderable;
            if (!Spinner.Stopped)
            {
                Spinner.SetAside(renderable is null ? null : AnsiText.Render(renderable, Consoles.Err));
            }
        }
    }

    private sealed class Scope(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose()
        {
            _onDispose?.Invoke();
            _onDispose = null;
        }
    }

    /// <summary>Step prefix: <c>1 of 4 · detail</c>.</summary>
    public static string ProgressMessage(int current, int total, string detail) => $"{current} of {total} · {detail}";

    /// <summary>
    /// Spinner text: <c>notebook: downloading (Sales)…</c>. <paramref name="name"/> is a display
    /// name (a GUID is shortened); <paramref name="detail"/> is appended after <c>·</c>.
    /// </summary>
    public static string StatusDetail(string module, string action, string? name = null, string? detail = null)
    {
        var text = $"{module}: {action}";
        if (!string.IsNullOrEmpty(name))
        {
            text = $"{text} ({FormatLabel(name)})";
        }

        if (!string.IsNullOrEmpty(detail))
        {
            text = $"{text} · {FormatLabel(detail)}";
        }

        return text + "…";
    }

    internal static string FormatLabel(string label, int maxLength = 48)
    {
        var text = label.Trim();
        if (Display.DisplayFormat.IsGuid(text))
        {
            return Display.DisplayFormat.FormatGuid(text);
        }

        return text.Length <= maxLength ? text : text[..(maxLength - 1)] + "…";
    }

    /// <summary>The active status message, if any.</summary>
    public static string? CurrentMessage => Message.Value;

    /// <summary>The aside under the active spinner, if any (tests / introspection).</summary>
    public static IRenderable? CurrentAside => Active.Value?.Aside;

    /// <summary>Show a spinner (or one plain line off-terminal) until the scope is disposed.</summary>
    public static IDisposable Busy(string message)
    {
        if (Active.Value is { } parent)
        {
            var previous = Message.Value;
            parent.Update(message);
            Message.Value = message;
            return new Scope(() =>
            {
                Message.Value = previous;
                if (previous is not null)
                {
                    parent.Update(previous);
                }
            });
        }

        var writer = LiveWriter();
        if (writer is null)
        {
            Consoles.Err.WriteLine(message);
            var outer = Message.Value;
            Message.Value = message;
            return new Scope(() => Message.Value = outer);
        }

        var console = Consoles.Err;
        var on = AnsiText.Render(new Text("x", Palette.Spinner), console);
        var split = on.IndexOf('x', StringComparison.Ordinal);
        var spinner = new LiveSpinner(
            writer,
            () => console.Profile.Width,
            message,
            split >= 0 ? on[..split] : string.Empty,
            split >= 0 ? on[(split + 1)..] : string.Empty,
            Animate);
        var previousActive = Active.Value;
        var previousMessage = Message.Value;
        Active.Value = new Handle(spinner);
        Message.Value = message;
        return new Scope(() =>
        {
            Message.Value = previousMessage;
            Active.Value = previousActive;
            spinner.Stop();
        });
    }

    /// <summary>Run <paramref name="work"/> under <see cref="Busy(string)"/>.</summary>
    public static T Busy<T>(string message, Func<T> work)
    {
        using (Busy(message))
        {
            return work();
        }
    }

    public static void Busy(string message, Action work)
    {
        using (Busy(message))
        {
            work();
        }
    }

    /// <summary>
    /// Replace the active message. Off-terminal, prints only when the message changes inside a
    /// <see cref="Busy(string)"/> scope. No-op outside any scope.
    /// </summary>
    public static void Update(string message)
    {
        var current = Message.Value;
        if (current == message)
        {
            return;
        }

        if (Active.Value is { } handle)
        {
            handle.Update(message);
            Message.Value = message;
            return;
        }

        if (current is not null)
        {
            Consoles.Err.WriteLine(message);
            Message.Value = message;
        }
    }

    /// <summary>Show <c>N%</c> after the active message; <c>null</c> removes it. Display-only; no-op off-terminal.</summary>
    public static void SetPercent(int? percent)
    {
        if (Active.Value is not { } handle || Message.Value is not { } message)
        {
            return;
        }

        handle.Update(percent is null ? message : $"{message} {percent}%");
    }

    /// <summary>
    /// Keep <paramref name="renderable"/> under the active spinner without stopping it (replaces any
    /// previous aside; <c>null</c> clears). Without a live spinner, prints it once.
    /// </summary>
    public static void SetAside(IRenderable? renderable)
    {
        if (Active.Value is { } handle)
        {
            handle.SetAside(renderable);
            return;
        }

        if (renderable is not null)
        {
            Consoles.Err.Write(renderable);
        }
    }

    /// <summary>Warning panel under the active spinner (prose-highlighted); printed once outside a spinner.</summary>
    public static void WarnAside(string? message) =>
        SetAside(Panels.Build(message, Palette.Warn, "Warning", "Warning."));

    public static void ClearAside() => Active.Value?.SetAside(null);

    /// <summary>
    /// Print a plain stderr line that must stay visible (e.g. a device-code sign-in hint). Drawn above a
    /// live spinner without stopping it; printed normally otherwise.
    /// </summary>
    public static void WriteLine(string line)
    {
        if (Active.Value is { Spinner.Stopped: false } handle)
        {
            handle.Spinner.WriteAbove(line);
            return;
        }

        Consoles.Err.WriteLine(line);
    }

    /// <summary>Stop the active spinner so following output is not drawn mid-block. Safe without one.</summary>
    public static void Clear() => Active.Value?.Spinner.Stop();

    /// <summary>Three-step spinner demo (<c>debug spinner</c>).</summary>
    public static void RunSwatch(double[]? stepSeconds = null, double percentInterval = 0.05)
    {
        stepSeconds ??= [1.0, 2.0, 5.0];
        string[] actions = ["connecting", "loading", "deploying"];
        var total = actions.Length;
        const string name = "Example";
        using (Busy(ProgressMessage(1, total, StatusDetail("debug", actions[0], name))))
        {
            Sleep(stepSeconds[0]);
            Update(ProgressMessage(2, total, StatusDetail("debug", actions[1], name)));
            Sleep(stepSeconds[1]);
            Update(ProgressMessage(3, total, StatusDetail("debug", actions[2], name)));
            if (stepSeconds[2] <= 0 || percentInterval <= 0)
            {
                SetPercent(0);
                SetPercent(100);
                return;
            }

            SetPercent(0);
            for (var percent = 1; percent <= 100; percent++)
            {
                Sleep(percentInterval);
                SetPercent(percent);
            }
        }
    }

    private static TextWriter? LiveWriter()
    {
        if (LiveWriterOverride is { } forced)
        {
            return forced;
        }

        // Only the real process stderr can be a live terminal; swapped consoles (tests) print lines.
        var isProcessStderr = ReferenceEquals(Consoles.Err, Consoles.ProcessErr);
        return isProcessStderr && !Console.IsErrorRedirected && Consoles.Err.Profile.Capabilities.Ansi
            ? Console.Error
            : null;
    }

    private static void Sleep(double seconds)
    {
        if (seconds > 0)
        {
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
        }
    }
}

/// <summary>Mutable <c>n of m</c> counter for batch spinner updates.</summary>
public sealed class BatchProgress(int total = 0)
{
    public int Current { get; private set; }

    public int Total { get; private set; } = total;

    /// <summary>Raise the total when an optional step is confirmed (e.g. joined model).</summary>
    public void PlanExtra(int count = 1)
    {
        if (count > 0)
        {
            Total += count;
        }
    }

    public void Advance(string detail)
    {
        Current++;
        ActivityStatus.Update(ActivityStatus.ProgressMessage(Current, Total, detail));
    }

    public void SkipPlanned()
    {
        if (Total > Current)
        {
            Total--;
        }
    }
}
