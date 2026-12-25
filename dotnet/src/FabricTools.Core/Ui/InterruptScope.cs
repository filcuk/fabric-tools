namespace FabricTools.Ui;

/// <summary>
/// Turns Ctrl+C into <see cref="Token"/> cancellation for its lifetime, so the caller can stop cleanly and say what is still
/// running. Keep the scope around work that watches the token: elsewhere Ctrl+C would appear to do nothing.
/// </summary>
public sealed class InterruptScope : IDisposable
{
    private readonly CancellationTokenSource _source;

    public InterruptScope(CancellationToken linked = default)
    {
        _source = CancellationTokenSource.CreateLinkedTokenSource(linked);
        Token = _source.Token;
        Console.CancelKeyPress += OnCancel;
    }

    public CancellationToken Token { get; }

    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancel;
        _source.Dispose();
    }

    private void OnCancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        try
        {
            _source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ctrl+C arrived while the scope was ending; there is nothing left to stop.
        }
    }
}
