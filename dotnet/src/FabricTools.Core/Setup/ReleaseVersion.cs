using System.Globalization;

namespace FabricTools.Setup;

/// <summary>
/// Release version ordering: <c>1.0.0-pre.1</c> &lt; <c>1.0.0</c> &lt; <c>1.0.0-hotfix.1</c> &lt; <c>1.0.1</c>.
/// </summary>
internal sealed class ReleaseVersion : IComparable<ReleaseVersion>
{
    private readonly int[] _core;
    private readonly int[] _suffix;
    private readonly int _rank;

    private ReleaseVersion(int[] core, int rank, int[] suffix) => (_core, _rank, _suffix) = (core, rank, suffix);

    /// <summary>A pre-release tag (<c>-pre.1</c>, <c>-rc.1</c>); hotfix tags are not.</summary>
    public bool IsPrerelease => _rank < 0;

    /// <summary>Strip a leading <c>v</c>.</summary>
    public static string Normalize(string value)
    {
        var text = value.Trim();
        return text.StartsWith('v') || text.StartsWith('V') ? text[1..] : text;
    }

    /// <summary>Drop the <c>.0</c> fourth segment Windows file versions carry (<c>0.3.0.0</c> → <c>0.3.0</c>).</summary>
    public static string CompactWindows(string value)
    {
        var text = Normalize(value);
        var parts = text.Split('.');
        return parts.Length == 4 && parts[3] == "0" ? string.Join('.', parts[..3]) : text;
    }

    public static ReleaseVersion Parse(string value) =>
        TryParse(value) ?? throw new UpdateCheckException($"invalid version: '{value}'");

    public static ReleaseVersion? TryParse(string value)
    {
        var text = Normalize(value).Split('+')[0].Trim();
        var dash = text.IndexOf('-', StringComparison.Ordinal);
        var suffix = dash < 0 ? string.Empty : text[(dash + 1)..];
        if (Numbers(dash < 0 ? text : text[..dash]) is not { } core)
        {
            return null;
        }

        if (suffix.Length == 0)
        {
            return new ReleaseVersion(core, 0, []);
        }

        var dot = suffix.IndexOf('.', StringComparison.Ordinal);
        var label = (dot < 0 ? suffix : suffix[..dot]).Trim();
        var rest = dot < 0 ? string.Empty : suffix[(dot + 1)..].Trim();
        var numbers = rest.Length == 0 ? [0] : Numbers(rest);
        return numbers is null ? null : new ReleaseVersion(core, label.Equals("hotfix", StringComparison.OrdinalIgnoreCase) ? 1 : -1, numbers);
    }

    public static bool IsNewer(string latest, string current) => Parse(latest).CompareTo(Parse(current)) > 0;

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var core = Compare(_core, other._core);
        return core != 0 ? core : _rank != other._rank ? _rank.CompareTo(other._rank) : Compare(_suffix, other._suffix);
    }

    /// <summary>Leading digits of each dotted segment; null when one has none.</summary>
    private static int[]? Numbers(string text)
    {
        var numbers = new List<int>();
        foreach (var segment in text.Split('.'))
        {
            var digits = string.Concat(segment.TakeWhile(char.IsAsciiDigit));
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return null;
            }

            numbers.Add(number);
        }

        return [.. numbers];
    }

    private static int Compare(int[] a, int[] b)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var order = a.ElementAtOrDefault(i).CompareTo(b.ElementAtOrDefault(i));
            if (order != 0)
            {
                return order;
            }
        }

        return 0;
    }
}
