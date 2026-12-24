using System.Globalization;
using System.Text.RegularExpressions;

namespace FabricTools.Display;

/// <summary>Informational GUID shortening (mirrors <c>fabric_tools.display</c>).</summary>
public static partial class Guids
{
    public const string GuidLengthEnv = "FABRIC_TOOLS_GUID_LENGTH";
    public const int DefaultGuidLength = 7;
    private const int FullGuidLength = 36;

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex GuidRegex();

    public static bool IsGuid(string value) => GuidRegex().IsMatch(value.Trim());

    /// <summary>
    /// GUID prefix length for display, or <c>null</c> for full GUIDs. Invalid values fall
    /// back to the default: a display preference must not fail the command.
    /// </summary>
    public static int? ResolveGuidLength(Func<string, string?>? getEnv = null)
    {
        var raw = (getEnv ?? Environment.GetEnvironmentVariable)(GuidLengthEnv);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultGuidLength;
        }

        var text = raw.Trim().ToLowerInvariant();
        if (text is "full" or "0" or "36")
        {
            return null;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value >= 1 && value < FullGuidLength)
        {
            return value;
        }

        return DefaultGuidLength;
    }

    /// <summary>Shorten a GUID to its prefix (e.g. <c>a1b2c3d</c>); non-GUIDs pass through.</summary>
    public static string FormatGuid(string value, int? length = null, Func<string, string?>? getEnv = null)
    {
        var text = value.Trim();
        if (!IsGuid(text))
        {
            return value;
        }

        var n = length ?? ResolveGuidLength(getEnv);
        if (n is null || n < 1 || n >= text.Length)
        {
            return text;
        }

        return text[..n.Value];
    }
}
