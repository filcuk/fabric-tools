using System.Globalization;

namespace FabricTools.Xmla;

/// <summary>
/// Hard limits around a tabular client call. AMO <c>Connect</c> ignores its own timeout and can hang, so the work runs on a
/// background thread that is abandoned on timeout or Ctrl+C. An abandoned run is stopped at its next stage, so it cannot
/// start saving after a failure was reported; if saving had already started, the error says the change may be in place.
/// </summary>
internal sealed class XmlaWatchdog
{
    private readonly object _gate = new();
    private readonly Queue<string> _stages = new();
    private string? _stage;
    private bool _abandoned;
    private bool _done;
    private XmlaRolesResult? _result;
    private XmlaRolesException? _error;

    private XmlaWatchdog()
    {
    }

    /// <summary>Run <paramref name="work"/>; <paramref name="onStage"/> is called on the calling thread.</summary>
    public static XmlaRolesResult Run(
        Func<Action<string>, XmlaRolesResult> work,
        TimeSpan connectTimeout,
        TimeSpan timeout,
        Action<string>? onStage = null,
        CancellationToken cancel = default) =>
        new XmlaWatchdog().RunCore(work, connectTimeout, timeout, onStage, cancel);

    private XmlaRolesResult RunCore(
        Func<Action<string>, XmlaRolesResult> work, TimeSpan connectTimeout, TimeSpan timeout, Action<string>? onStage, CancellationToken cancel)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var wake = cancel.Register(() =>
        {
            lock (_gate)
            {
                Monitor.PulseAll(_gate);
            }
        });
        new Thread(() => Work(work)) { IsBackground = true, Name = "xmla-role" }.Start();

        while (true)
        {
            string? next = null;
            lock (_gate)
            {
                if (_stages.Count > 0)
                {
                    next = _stages.Dequeue();
                }
                else if (_done)
                {
                    return _error is null ? _result! : throw _error;
                }
                else if (cancel.IsCancellationRequested)
                {
                    _abandoned = true;
                    throw new XmlaRolesException("Aborted by user." + SavingNote(), "cancelled", stage: _stage);
                }
                else
                {
                    var connecting = _stage is null or XmlaStages.Connecting;
                    var limit = connecting && connectTimeout < timeout ? connectTimeout : timeout;
                    var remaining = limit - started.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                    {
                        _abandoned = true;
                        throw connecting ? ConnectHung(limit) : TimedOut(limit);
                    }

                    // Round up: a zero-millisecond wait would spin until the deadline.
                    Monitor.Wait(_gate, TimeSpan.FromMilliseconds(Math.Min(Math.Ceiling(remaining.TotalMilliseconds), int.MaxValue)));
                }
            }

            if (next is not null)
            {
                onStage?.Invoke(next);
            }
        }
    }

    private void Work(Func<Action<string>, XmlaRolesResult> work)
    {
        XmlaRolesResult? result = null;
        XmlaRolesException? error = null;
        try
        {
            result = work(EnterStage);
        }
        catch (XmlaRolesException exc)
        {
            error = exc.Stage is null ? new XmlaRolesException(exc.Message, exc.Code, exc.Detail, _stage) : exc;
        }
        catch (Exception exc)
        {
            error = new XmlaRolesException(exc.Message, "unexpected", exc.ToString(), _stage);
        }

        lock (_gate)
        {
            _result = result;
            _error = error;
            _done = true;
            Monitor.PulseAll(_gate);
        }
    }

    private void EnterStage(string stage)
    {
        lock (_gate)
        {
            if (_abandoned)
            {
                throw new OperationCanceledException("XMLA role operation was abandoned.");
            }

            _stage = stage;
            _stages.Enqueue(stage);
            Monitor.PulseAll(_gate);
        }
    }

    private static XmlaRolesException ConnectHung(TimeSpan limit) => new(
        $"XMLA connect did not finish within {Seconds(limit)}s. For My workspace confirm Premium/PPU/Fabric capacity "
        + $"with XMLA read/write. Adjust {XmlaRoles.ConnectTimeoutEnv} / {XmlaRoles.TimeoutEnv} if needed.",
        "connect_failed",
        stage: XmlaStages.Connecting);

    private XmlaRolesException TimedOut(TimeSpan limit) => new(
        $"XMLA role operation timed out after {Seconds(limit)}s during stage '{_stage}' "
        + $"(set {XmlaRoles.TimeoutEnv} / {XmlaRoles.ConnectTimeoutEnv} to adjust limits).{SavingNote()}",
        "timeout",
        stage: _stage);

    private string SavingNote() => _stage == XmlaStages.Saving
        ? " The change may still have been saved; check with fabric-tools semantic-model role list."
        : string.Empty;

    private static string Seconds(TimeSpan value) => value.TotalSeconds.ToString("G6", CultureInfo.InvariantCulture);
}
