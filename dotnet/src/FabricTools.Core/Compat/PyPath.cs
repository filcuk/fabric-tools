namespace FabricTools.Compat;

/// <summary>
/// Python <c>pathlib</c> string semantics needed for parity: the normalized <c>str(Path(x))</c>
/// form used in messages, <c>.name</c>, <c>.suffix</c> and <c>.with_name</c>.
/// </summary>
/// <remarks>
/// Windows flavour on Windows (<c>/</c> becomes <c>\</c>), POSIX elsewhere. Empty and <c>.</c>
/// segments are dropped; <c>..</c> is kept (pathlib does not collapse it).
/// </remarks>
public static class PyPath
{
    private static char Sep => Path.DirectorySeparatorChar;

    /// <summary><c>str(Path(path))</c>.</summary>
    public static string Normalize(string path)
    {
        var text = OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
        var (prefix, segments) = Split(text);
        var joined = string.Join(Sep, segments);
        if (prefix.Length == 0)
        {
            return joined.Length == 0 ? "." : joined;
        }

        return prefix + joined;
    }

    /// <summary><c>Path(path).name</c> (empty for <c>.</c> and bare roots).</summary>
    public static string Name(string path)
    {
        var (_, segments) = Split(OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path);
        return segments.Count == 0 ? string.Empty : segments[^1];
    }

    /// <summary><c>Path(name).suffix</c>: last dot suffix (empty for dotfiles; <c>.</c> for a trailing dot, as in Python 3.12+).</summary>
    public static string Suffix(string path)
    {
        var name = Name(path);
        var i = name.LastIndexOf('.');
        return i > 0 ? name[i..] : string.Empty;
    }

    /// <summary><c>Path(path).stem</c>: the name without its <see cref="Suffix"/>.</summary>
    public static string Stem(string path)
    {
        var name = Name(path);
        return name[..^Suffix(name).Length];
    }

    /// <summary><c>Path(path).with_name(name)</c>.</summary>
    /// <exception cref="ArgumentException">The path has an empty name (pathlib raises ValueError).</exception>
    public static string WithName(string path, string name)
    {
        var text = OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
        var (prefix, segments) = Split(text);
        if (segments.Count == 0)
        {
            throw new ArgumentException($"{Normalize(path)} has an empty name", nameof(path));
        }

        segments[^1] = name;
        return prefix + string.Join(Sep, segments);
    }

    /// <summary><c>Path(path).as_posix()</c>.</summary>
    public static string AsPosix(string path) => Normalize(path).Replace('\\', '/');

    /// <summary>Absolute, normalized path (stand-in for <c>Path.resolve()</c>).</summary>
    public static string Resolve(string path) => Path.GetFullPath(path);

    /// <summary>Path equality as pathlib compares them (case-insensitive on Windows).</summary>
    public static bool SamePath(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static (string Prefix, List<string> Segments) Split(string text)
    {
        var prefix = Prefix(text);
        var rest = text[prefix.Length..];
        var segments = rest.Split(Sep).Where(s => s.Length > 0 && s != ".").ToList();
        return (prefix, segments);
    }

    private static string Prefix(string text)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (text.StartsWith("//", StringComparison.Ordinal) && !text.StartsWith("///", StringComparison.Ordinal))
            {
                return "//";
            }

            return text.StartsWith('/') ? "/" : string.Empty;
        }

        if (text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var server = text.IndexOf('\\', 2);
            if (server < 0)
            {
                return text + "\\";
            }

            var share = text.IndexOf('\\', server + 1);
            return share < 0 ? text + "\\" : text[..(share + 1)];
        }

        if (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':')
        {
            return text.Length >= 3 && text[2] == '\\' ? text[..3] : text[..2];
        }

        return text.StartsWith('\\') ? "\\" : string.Empty;
    }
}
