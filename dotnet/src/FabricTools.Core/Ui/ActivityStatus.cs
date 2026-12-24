using Spectre.Console;

namespace FabricTools.Ui;

/// <summary>
/// Transient activity spinner on stderr for long-running work (mirrors <c>fabric_tools.status</c>).
/// Green dots, primary text. Non-interactive stderr runs the work with no output.
/// </summary>
public static class ActivityStatus
{
    private static readonly AsyncLocal<Handle?> Active = new();

    private sealed class Handle(StatusContext context, string message)
    {
        public string Message { get; set; } = message;

        public void Show(string text)
        {
            context.Status(Markup.Escape(text));
            context.Refresh();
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
        if (Display.Guids.IsGuid(text))
        {
            return Display.Guids.FormatGuid(text);
        }

        return text.Length <= maxLength ? text : text[..(maxLength - 1)] + "…";
    }

    /// <summary>Run <paramref name="work"/> under a spinner. Nested calls reuse the active spinner.</summary>
    public static T Busy<T>(string message, Func<T> work)
    {
        if (Active.Value is { } existing)
        {
            Update(message);
            return work();
        }

        var console = Consoles.Err;
        if (!console.Profile.Capabilities.Interactive)
        {
            return work();
        }

        return console.Status()
            .Spinner(Spinner.Known.Dots)
            .SpinnerStyle(Palette.Spinner)
            .Start(Markup.Escape(message), ctx =>
            {
                Active.Value = new Handle(ctx, message);
                try
                {
                    return work();
                }
                finally
                {
                    Active.Value = null;
                }
            });
    }

    public static void Busy(string message, Action work) => Busy(message, () =>
    {
        work();
        return 0;
    });

    /// <summary>Replace the active spinner message (no-op without a spinner).</summary>
    public static void Update(string message)
    {
        if (Active.Value is not { } handle)
        {
            return;
        }

        handle.Message = message;
        handle.Show(message);
    }

    /// <summary>Show <c>N%</c> after the active message; <c>null</c> removes it. Display-only.</summary>
    public static void SetPercent(int? percent)
    {
        if (Active.Value is not { } handle)
        {
            return;
        }

        handle.Show(percent is null ? handle.Message : $"{handle.Message} {percent}%");
    }

    /// <summary>
    /// Called before printing a panel. Spectre draws writes to the same console above the live
    /// spinner, so nothing needs stopping yet; kept as the single hook for later stop/resume needs.
    /// </summary>
    public static void Clear()
    {
    }

    /// <summary>Three-step spinner demo (<c>debug spinner</c>).</summary>
    public static void RunSwatch(double[]? stepSeconds = null, double percentInterval = 0.05)
    {
        stepSeconds ??= [1.0, 2.0, 5.0];
        string[] actions = ["connecting", "loading", "deploying"];
        var total = actions.Length;
        const string name = "Example";
        Busy(ProgressMessage(1, total, StatusDetail("debug", actions[0], name)), () =>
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
        });
    }

    private static void Sleep(double seconds)
    {
        if (seconds > 0)
        {
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
        }
    }
}
