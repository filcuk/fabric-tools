using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FabricTools.Platform;

/// <summary>The user's persistent PATH value (Windows: <c>HKCU\Environment\Path</c>), with <c>%VAR%</c> references kept.</summary>
public interface IUserPathStore
{
    string Read();

    void Write(string value);
}

/// <summary>Default store and entry helpers.</summary>
public static class UserPath
{
    public static IUserPathStore Default { get; } =
        OperatingSystem.IsWindows() ? new WindowsUserPathStore() : new UnsupportedUserPathStore();

    /// <summary>
    /// Put <paramref name="directory"/> first, moving an existing entry, so the install wins over other
    /// <c>fabric-tools</c> shims such as pip Scripts. True when PATH changed.
    /// </summary>
    public static bool EnsureFirst(this IUserPathStore store, string directory)
    {
        var parts = Split(store.Read());
        var others = parts.Where(p => !Same(p, directory)).ToList();
        if (parts.Count > 0 && Same(parts[0], directory) && others.Count == parts.Count - 1)
        {
            return false;
        }

        store.Write(string.Join(';', others.Prepend(directory)));
        return true;
    }

    /// <summary>Remove every entry for <paramref name="directory"/>. True when PATH changed.</summary>
    public static bool Remove(this IUserPathStore store, string directory)
    {
        var parts = Split(store.Read());
        var kept = parts.Where(p => !Same(p, directory)).ToList();
        if (kept.Count == parts.Count)
        {
            return false;
        }

        store.Write(string.Join(';', kept));
        return true;
    }

    public static bool Contains(this IUserPathStore store, string directory) => Split(store.Read()).Any(p => Same(p, directory));

    internal static List<string> Split(string value) => [.. value.Split(';').Where(p => p.Trim().Length > 0)];

    internal static bool Same(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    internal static string Normalize(string value)
    {
        var text = Environment.ExpandEnvironmentVariables(value.Trim()).Replace('/', '\\');
        try
        {
            // Full paths only: a relative PATH entry must not match because of the current folder.
            return (Path.IsPathFullyQualified(text) ? Path.GetFullPath(text) : text).TrimEnd('\\');
        }
        catch (ArgumentException)
        {
            return text.TrimEnd('\\');
        }
    }
}

internal sealed class UnsupportedUserPathStore : IUserPathStore
{
    public string Read() => string.Empty;

    public void Write(string value) =>
        throw new PlatformNotSupportedForEnvException("Changing the user PATH is only supported on Windows.");
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsUserPathStore : IUserPathStore
{
    private const string KeyPath = "Environment";
    private const string ValueName = "Path";

    public string Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);

        // Unexpanded: writing back expanded values would freeze %VAR% entries.
        return key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? string.Empty;
    }

    public void Write(string value)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(KeyPath))
        {
            key.SetValue(ValueName, value, RegistryValueKind.ExpandString);
        }

        WindowsUserEnvironmentStore.BroadcastEnvironmentChange();
    }
}
