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
    /// Normalized path that keeps a trailing separator when <paramref name="path"/> means a folder: it was typed with
    /// one, or has no name of its own (<c>.</c>, <c>..</c>, a root). A bare drive (<c>C:</c>) stays unmarked.
    /// </summary>
    public static string MarkFolder(string path)
    {
        var normalized = PyPath.Normalize(path);
        if (IsFolder(normalized) || normalized.EndsWith(':'))
        {
            return normalized;
        }

        return IsFolder(path) || PyPath.Name(normalized) is "" or ".."
            ? normalized + Path.DirectorySeparatorChar
            : normalized;
    }

    /// <summary>True for a path that ends with a separator (see <see cref="MarkFolder"/>).</summary>
    public static bool IsFolder(string path) => Path.EndsInDirectorySeparator(path);

    /// <summary>
    /// True when the download needs the remote name: no path, or a folder that is not the artifact itself (a path
    /// <paramref name="normalize"/> leaves unchanged, such as <c>etl.Notebook\</c>).
    /// </summary>
    public static bool NeedsRemoteName(string? file, Func<string, string> normalize)
    {
        if (file is null)
        {
            return true;
        }

        if (!IsFolder(file))
        {
            return false;
        }

        var path = PyPath.Normalize(file);
        return PyPath.Name(path) is "" or ".." || normalize(path) != path;
    }

    /// <summary>
    /// Final local path of every download: given paths go through <paramref name="normalize"/>; the rest get the remote
    /// name plus <paramref name="extension"/>, in the given folder or the current one, unique within that folder.
    /// </summary>
    public static List<WorkItem> ResolveDownloadFiles(
        IReadOnlyList<WorkItem> items, string extension, Func<string, string> normalize, Func<Target, string> remoteName)
    {
        var resolved = items.ToArray();
        var byFolder = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < resolved.Length; i++)
        {
            var file = resolved[i].File;
            if (!NeedsRemoteName(file, normalize))
            {
                resolved[i] = resolved[i] with { File = normalize(PyPath.Normalize(file!)) };
                continue;
            }

            if (resolved[i].Target is null)
            {
                throw new ParseException($"download --target folder '{file}' needs --origin for the item name");
            }

            var folder = file is null ? "." : PyPath.Normalize(file);
            if (!byFolder.TryGetValue(folder, out var indexes))
            {
                byFolder[folder] = indexes = [];
            }

            indexes.Add(i);
        }

        foreach (var (folder, indexes) in byFolder)
        {
            var names = DefaultDownloadPaths(indexes.Select(i => remoteName(resolved[i].Target!)), extension);
            foreach (var (index, name) in indexes.Zip(names))
            {
                resolved[index] = resolved[index] with { File = folder == "." ? name : Path.Combine(folder, name) };
            }
        }

        return [.. resolved];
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
