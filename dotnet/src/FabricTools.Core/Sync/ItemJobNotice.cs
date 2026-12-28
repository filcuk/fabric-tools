using FabricTools.Platform;
using FabricTools.Ui;

namespace FabricTools.Sync;

/// <summary>How following one job ended. <see cref="Unknown"/>: contact was lost and the job may still be running.</summary>
internal enum JobOutcome
{
    Completed,
    Failed,
    Unknown,
}

/// <summary>The <c>--notify</c> desktop notification: one per command, however many jobs it followed.</summary>
internal static class ItemJobNotice
{
    /// <summary>Best effort: a notification that cannot be shown never changes the command's result.</summary>
    public static void Send(
        IDesktopNotifier notifier, ItemJobSpec spec, IReadOnlyList<(JobTarget Target, JobOutcome Outcome)> results, CancellationToken cancel)
    {
        if (results.Count == 0)
        {
            return;
        }

        var (title, body) = Text(spec, results);
        var shown = false;
        try
        {
            shown = notifier.Show(title, body, results.Any(r => r.Outcome != JobOutcome.Completed), cancel);
        }
#pragma warning disable CA1031 // Best effort, see above.
        catch (Exception)
        {
        }
#pragma warning restore CA1031

        if (!shown)
        {
            Echo.Line("Could not show a desktop notification.", Palette.Dim, err: true);
        }
    }

    /// <summary>One job: its outcome and item. Several: the counts, then the items that did not complete (else all).</summary>
    internal static (string Title, string Body) Text(ItemJobSpec spec, IReadOnlyList<(JobTarget Target, JobOutcome Outcome)> results)
    {
        var verb = char.ToUpperInvariant(spec.Verb[0]) + spec.Verb[1..];
        if (results is [var (target, outcome)])
        {
            var result = outcome switch
            {
                JobOutcome.Completed => "completed",
                JobOutcome.Failed => "failed",
                _ => "status unknown",
            };
            return ($"{verb} {result}", target.Where);
        }

        var plural = verb + (verb.EndsWith("sh", StringComparison.Ordinal) ? "es" : "s");
        var bad = results.Where(r => r.Outcome != JobOutcome.Completed).ToList();
        var failed = bad.Count(r => r.Outcome == JobOutcome.Failed);
        List<string> counts = [$"{results.Count - bad.Count} completed"];
        if (failed > 0)
        {
            counts.Add($"{failed} failed");
        }

        if (bad.Count > failed)
        {
            counts.Add($"{bad.Count - failed} unknown");
        }

        return ($"{plural}: {string.Join(", ", counts)}", string.Join('\n', (bad.Count > 0 ? bad : results).Select(r => r.Target.Where)));
    }
}
