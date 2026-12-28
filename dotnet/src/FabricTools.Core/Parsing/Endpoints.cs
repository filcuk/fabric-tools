namespace FabricTools.Parsing;

/// <summary>Invalid CLI origin/target combination (Python <c>ParseError</c>).</summary>
public sealed class ParseException(string message) : Exception(message);

/// <summary>
/// One remote selector: <c>workspaceId</c> (create), <c>workspaceId:itemId</c>, or
/// <c>workspaceId:*</c> (wildcard, expanded before use).
/// </summary>
public sealed record Target(string WorkspaceId, string? ItemId = null, bool Wildcard = false)
{
    public bool IsCreate => ItemId is null && !Wildcard;

    public string Label()
    {
        if (Wildcard)
        {
            return $"{WorkspaceId}:*";
        }

        return string.IsNullOrEmpty(ItemId) ? WorkspaceId : $"{WorkspaceId}:{ItemId}";
    }
}

/// <summary>
/// Internal work unit. <see cref="Target"/> is the tracked remote (download source remote, or
/// deploy/compare/delete destination remote). <see cref="File"/> is a local path.
/// <see cref="Origin"/> is a remote-to-remote source when present.
/// </summary>
public sealed record WorkItem(Target? Target, string? File, Target? Origin = null);

/// <summary>Parsed <c>--origin</c> / <c>--target</c> values after remote-vs-path classification.</summary>
public sealed record ClassifiedEndpoints(
    IReadOnlyList<Target> OriginRemotes,
    IReadOnlyList<string> OriginPaths,
    IReadOnlyList<Target> TargetRemotes,
    IReadOnlyList<string> TargetPaths);
