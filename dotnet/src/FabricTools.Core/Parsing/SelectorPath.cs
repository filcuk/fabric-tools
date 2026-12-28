using FabricTools.Compat;

namespace FabricTools.Parsing;

/// <summary>A remote selector read from a link: workspace, optional item and the type segment between them.</summary>
public sealed record SelectorLink(string WorkspaceId, string? ItemId, string? Slug);

/// <summary>
/// Remote selectors written as URL paths: <c>ws/&lt;type&gt;/item</c>, portal links
/// (<c>https://app.fabric.microsoft.com/groups/ws/&lt;type&gt;/item?…</c>) and REST links
/// (<c>…/v1/workspaces/ws/&lt;type&gt;/item</c>, <c>…/v1.0/myorg/groups/ws/&lt;type&gt;/item</c>).
/// </summary>
public static class SelectorPath
{
    /// <summary>
    /// Parse <paramref name="text"/> as a link selector, or <c>null</c> when it is not one.
    /// A link with a host, or a path starting at <c>groups/</c> / <c>workspaces/</c>, may carry
    /// trailing segments (e.g. a report page). A bare path must be exactly <c>ws/&lt;type&gt;/item</c>
    /// or <c>ws/</c>, so ordinary local paths with GUID-named folders stay paths.
    /// </summary>
    public static SelectorLink? TryParse(string text)
    {
        var rest = text.Trim();
        var hasHost = TryStripSchemeAndHost(ref rest);
        if (!hasHost && !rest.Contains('/', StringComparison.Ordinal))
        {
            return null;
        }

        var cut = rest.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            rest = rest[..cut];
        }

        var segments = rest.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var i = 0;
        if (i < segments.Length && IsSegment(segments[i], "v1"))
        {
            i++;
        }
        else if (i + 1 < segments.Length && IsSegment(segments[i], "v1.0") && IsSegment(segments[i + 1], "myorg"))
        {
            i += 2;
        }

        var prefixed = i < segments.Length && (IsSegment(segments[i], "groups") || IsSegment(segments[i], "workspaces"));
        if (prefixed)
        {
            i++;
        }
        else if (hasHost || i > 0)
        {
            return null;
        }

        if (i >= segments.Length || !PyUuid.TryNormalize(segments[i], out var workspaceId))
        {
            return null;
        }

        var remaining = segments.Length - i - 1;
        var lenient = hasHost || prefixed;
        if (remaining >= 2
            && (lenient || remaining == 2)
            && !PyUuid.IsUuid(segments[i + 1])
            && PyUuid.TryNormalize(segments[i + 2], out var itemId))
        {
            return new SelectorLink(workspaceId, itemId, segments[i + 1]);
        }

        if (remaining == 0 || lenient)
        {
            return new SelectorLink(workspaceId, null, remaining > 0 ? segments[i + 1] : null);
        }

        return null;
    }

    /// <summary>True when <paramref name="text"/> is an <c>http</c> / <c>https</c> URL (never a local path).</summary>
    public static bool IsWebUrl(string text)
    {
        var trimmed = text.Trim();
        return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Extra error hint for a URL that did not parse, or empty.</summary>
    public static string FailureHint(string text) =>
        text.Contains("/groups/me/", StringComparison.OrdinalIgnoreCase)
            ? " (My workspace links have no workspace GUID; use workspaceId:itemId from `inspect workspace list`)"
            : string.Empty;

    private static bool TryStripSchemeAndHost(ref string text)
    {
        var marker = text.IndexOf("://", StringComparison.Ordinal);
        if (marker <= 0 || !text[..marker].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
        {
            return false;
        }

        var afterHost = text.IndexOf('/', marker + 3);
        text = afterHost < 0 ? string.Empty : text[afterHost..];
        return true;
    }

    private static bool IsSegment(string segment, string expected) =>
        string.Equals(segment, expected, StringComparison.OrdinalIgnoreCase);
}
