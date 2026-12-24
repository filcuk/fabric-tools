using System.Text;

namespace FabricTools.Ui;

/// <summary>
/// In-place spinner block on a terminal stream: one spinner line plus optional pre-rendered
/// aside lines (e.g. a Warning panel). Redraws by moving the cursor back over the previous
/// block and erasing it, so stopping leaves the cursor where the block started (no blank line,
/// unlike Rich <c>Live.stop</c>) and never redirects other output.
/// </summary>
internal sealed class LiveSpinner : IDisposable
{
    // Rich "dots" spinner, 80 ms per frame.
    internal static readonly string[] Frames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(80);

    private const string Esc = "\u001b[";
    private const string HideCursor = Esc + "?25l";
    private const string ShowCursor = Esc + "?25h";

    private readonly TextWriter _writer;
    private readonly Func<int> _width;
    private readonly string _frameStyleOn;
    private readonly string _frameStyleOff;
    private readonly Lock _gate = new();
    private readonly Timer? _timer;
    private string _text;
    private string? _aside;
    private int _frame;
    private int _linesDrawn;

    public LiveSpinner(TextWriter writer, Func<int> width, string text, string frameStyleOn, string frameStyleOff, bool animate = true)
    {
        _writer = writer;
        _width = width;
        _text = text;
        _frameStyleOn = frameStyleOn;
        _frameStyleOff = frameStyleOff;
        _writer.Write(HideCursor);
        Draw();
        if (animate)
        {
            _timer = new Timer(_ => Tick(), null, Interval, Interval);
        }
    }

    public bool Stopped { get; private set; }

    public string Text
    {
        get
        {
            lock (_gate)
            {
                return _text;
            }
        }
    }

    /// <summary>Replace the spinner text.</summary>
    public void Update(string text)
    {
        lock (_gate)
        {
            _text = text;
            Draw();
        }
    }

    /// <summary>Replace the pre-rendered lines under the spinner (<c>null</c> clears).</summary>
    public void SetAside(string? rendered)
    {
        lock (_gate)
        {
            _aside = rendered;
            Draw();
        }
    }

    /// <summary>Print a stable line above the spinner block (it survives later redraws).</summary>
    public void WriteAbove(string line)
    {
        lock (_gate)
        {
            if (Stopped)
            {
                _writer.WriteLine(line);
                _writer.Flush();
                return;
            }

            _writer.Write(EraseBlock() + line + "\n");
            _linesDrawn = 0;
            Draw();
        }
    }

    /// <summary>Erase the block and restore the cursor. Safe to call twice.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (Stopped)
            {
                return;
            }

            Stopped = true;
            _timer?.Dispose();
            _writer.Write(EraseBlock() + ShowCursor);
            _writer.Flush();
            _linesDrawn = 0;
        }
    }

    public void Dispose() => Stop();

    internal void Tick()
    {
        lock (_gate)
        {
            _frame = (_frame + 1) % Frames.Length;
            Draw();
        }
    }

    private void Draw()
    {
        if (Stopped)
        {
            return;
        }

        var block = new StringBuilder(EraseBlock());
        block.Append(_frameStyleOn).Append(Frames[_frame]).Append(_frameStyleOff).Append(' ').Append(Fit(_text));
        _linesDrawn = 1;
        if (!string.IsNullOrEmpty(_aside))
        {
            var lines = _aside.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            foreach (var line in lines)
            {
                block.Append('\n').Append(line);
            }

            _linesDrawn += lines.Length;
        }

        _writer.Write(block.ToString());
        _writer.Flush();
    }

    /// <summary>Carriage return, cursor up over earlier lines, erase to end of screen.</summary>
    private string EraseBlock()
    {
        if (_linesDrawn == 0)
        {
            return string.Empty;
        }

        var up = _linesDrawn > 1 ? $"{Esc}{_linesDrawn - 1}A" : string.Empty;
        return "\r" + up + Esc + "0J";
    }

    /// <summary>Keep the spinner line on one row so the redraw arithmetic holds.</summary>
    private string Fit(string text)
    {
        var single = text.Replace('\n', ' ');
        var max = Math.Max(1, _width() - 3);
        return single.Length <= max ? single : string.Concat(single.AsSpan(0, max - 1), "…");
    }
}
