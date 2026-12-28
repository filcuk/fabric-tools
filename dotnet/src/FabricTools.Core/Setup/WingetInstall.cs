namespace FabricTools.Setup;

/// <summary>
/// Recognises an exe that winget installed. winget keeps portable packages in
/// <c>…\WinGet\Packages\filcuk.fabric-tools_&lt;source&gt;\</c> (under <c>%LOCALAPPDATA%\Microsoft</c> or <c>%ProgramFiles%</c>)
/// and links them from <c>…\WinGet\Links\</c>; such an install is updated and removed by winget, not <c>setup</c>.
/// </summary>
public static class WingetInstall
{
    public const string PackageId = "filcuk.fabric-tools";

    public const string Upgrade = "winget upgrade " + PackageId;

    public const string Uninstall = "winget uninstall " + PackageId;

    private const string PackagesSegment = @"\WinGet\Packages\" + PackageId + "_";

    public static bool IsWingetPath(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath))
        {
            return false;
        }

        var path = Resolve(exePath).Replace('/', '\\');
        return path.Contains(PackagesSegment, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Target of a <c>WinGet\Links</c> symlink; the path itself when it is not a link or cannot be read.</summary>
    private static string Resolve(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return path;
        }
    }
}
