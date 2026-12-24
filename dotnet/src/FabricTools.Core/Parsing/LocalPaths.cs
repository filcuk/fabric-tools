using FabricTools.Compat;

namespace FabricTools.Parsing;

/// <summary>Download destination naming and kind-suffix helpers (mirrors <c>fabric_tools.parsing</c>).</summary>
public static class LocalPaths
{
    private const string InvalidFilenameChars = "<>:\"/\\|?*";

    /// <summary>Make a remote display name safe as a single path segment.</summary>
    public static string SanitizeDownloadFilename(string name)
    {
        var cleaned = string.Concat(name.Trim().Select(ch =>
            InvalidFilenameChars.Contains(ch, StringComparison.Ordinal) || ch < ' ' ? '_' : ch));
        cleaned = cleaned.TrimEnd(' ', '.');
        return cleaned.Length > 0 ? cleaned : "download";
    }

    /// <summary>
    /// Unique cwd-relative paths from display names and an extension (with or without the dot).
    /// Duplicates in one batch get <c> (2)</c>, <c> (3)</c>, … before the extension.
    /// </summary>
    public static List<string> DefaultDownloadPaths(IEnumerable<string> displayNames, string extension)
    {
        if (!extension.StartsWith('.'))
        {
            extension = "." + extension;
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>();
        foreach (var rawName in displayNames)
        {
            var stem = SanitizeDownloadFilename(rawName);
            var candidate = stem + extension;
            var n = 2;
            while (used.Contains(candidate))
            {
                candidate = $"{stem} ({n}){extension}";
                n++;
            }

            used.Add(candidate);
            paths.Add(candidate);
        }

        return paths;
    }

    /// <summary>
    /// Append a kind suffix when missing (mirrors <c>ResolveManifestPath</c>). Paths whose name
    /// already ends with an accepted suffix, or that <paramref name="bareContentOk"/> accepts
    /// (an existing contentful bare folder), are returned unchanged. When
    /// <paramref name="acceptedSuffixes"/> is omitted the canonical and lowercase forms are accepted.
    /// </summary>
    public static string EnsureKindPathSuffix(
        string path,
        string canonicalSuffix,
        IReadOnlyList<string>? acceptedSuffixes = null,
        Func<string, bool>? bareContentOk = null)
    {
        var folder = PyPath.Normalize(path);
        if (!canonicalSuffix.StartsWith('.'))
        {
            canonicalSuffix = "." + canonicalSuffix;
        }

        IReadOnlyList<string> accepted = acceptedSuffixes is { Count: > 0 }
            ? acceptedSuffixes
            : [canonicalSuffix, canonicalSuffix.ToLowerInvariant()];
        var name = PyPath.Name(folder);
        if (accepted.Any(suffix => name.EndsWith(suffix, StringComparison.Ordinal)))
        {
            return folder;
        }

        if (bareContentOk is not null && bareContentOk(folder))
        {
            return folder;
        }

        return PyPath.WithName(folder, name + canonicalSuffix);
    }
}
