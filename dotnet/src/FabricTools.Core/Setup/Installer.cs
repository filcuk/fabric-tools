using System.Diagnostics;
using FabricTools.Platform;

namespace FabricTools.Setup;

/// <summary>Install, uninstall or cleanup failed.</summary>
public sealed class SetupException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Folders under <c>%LOCALAPPDATA%\fabric-tools</c>.</summary>
public sealed record SetupPaths(string Root)
{
    public const string RootName = "fabric-tools";
    public const string CacheName = "cache";
    public const string ExeName = "fabric-tools.exe";

    /// <summary>Holds the installed exe; on the user PATH.</summary>
    public string App => Path.Combine(Root, "app");

    public string Exe => Path.Combine(App, ExeName);

    /// <summary>Launcher written by <c>setup install</c> of a Python install.</summary>
    public string Cmd => Path.Combine(App, "fabric-tools.cmd");

    /// <summary>Downloaded release and the script that installs it.</summary>
    public string Update => Path.Combine(Root, "update");

    /// <summary>Update-check result, and what old Python exes unpacked here.</summary>
    public string Cache => Path.Combine(Root, CacheName);

    /// <summary>Install folder of early Python versions.</summary>
    public string LegacyBin => Path.Combine(Root, "bin");

    /// <summary>Unpack folder of early Python versions.</summary>
    public string LegacyCache => Path.Combine(Root, RootName);

    public static SetupPaths FromEnvironment(Func<string, string?>? getEnv = null)
    {
        var local = (getEnv ?? Environment.GetEnvironmentVariable)("LOCALAPPDATA");
        return string.IsNullOrEmpty(local)
            ? throw new SetupException("LOCALAPPDATA is not set; cannot choose install directory.")
            : new SetupPaths(Path.Combine(local, RootName));
    }
}

public enum InstallState
{
    NotInstalled,
    Incomplete,
    Installed,
}

public sealed record InstallResult(string Launcher, string Directory, bool PathChanged, bool LegacyRemoved, bool CacheRemoved);

/// <summary><paramref name="Scheduled"/>: folders removed once this process has exited. <paramref name="Failed"/>: still in use elsewhere.</summary>
public sealed record UninstallResult(bool PathChanged, IReadOnlyList<string> Deleted, IReadOnlyList<string> Scheduled, IReadOnlyList<string> Failed);

/// <summary><c>Winget</c>: the running exe was installed by winget; <c>InstallDirectory</c> is then its winget folder.</summary>
public sealed record SetupStatus(
    InstallState State, string Version, string InstallDirectory, bool OnUserPath, string? Which, bool CachePresent, bool Winget = false);

/// <summary>
/// Per-user install (mirrors <c>path_setup.py</c>). The .NET build is one file, so installing means copying the running exe;
/// everything else in the folders is left over from Python versions.
/// </summary>
public sealed class Installer(
    SetupPaths paths,
    IUserPathStore? userPath = null,
    string? runningExe = null,
    Action<string, IReadOnlyList<string>>? runHelper = null,
    Func<string, string?>? getEnv = null)
{
    private readonly IUserPathStore _userPath = userPath ?? UserPath.Default;
    private readonly string? _runningExe = runningExe ?? SingleFileExe();
    private readonly Action<string, IReadOnlyList<string>> _runHelper = runHelper ?? HelperScript.Start;

    public SetupPaths Paths { get; } = paths;

    /// <summary>The running exe was installed by winget, which then owns updates and removal.</summary>
    public bool ManagedByWinget => WingetInstall.IsWingetPath(_runningExe);

    /// <summary>Path of the published single-file exe, or null for a development build.</summary>
    internal static string? SingleFileExe()
    {
#pragma warning disable IL3000 // An empty location is how a single-file build is recognised.
        return string.IsNullOrEmpty(typeof(Installer).Assembly.Location) ? Environment.ProcessPath : null;
#pragma warning restore IL3000
    }

    public InstallResult Install()
    {
        if (_runningExe is null)
        {
            throw new SetupException("setup install needs the release fabric-tools.exe; this is a development build.");
        }

        try
        {
            Directory.CreateDirectory(Paths.App);
            if (!UserPath.Same(_runningExe, Paths.Exe))
            {
                ReplaceExe(_runningExe, Paths.Exe);
            }

            // Files of an earlier Python build, and a replaced exe that has stopped running.
            foreach (var entry in FileTree.Children(Paths.App).Where(e => !UserPath.Same(e, Paths.Exe)))
            {
                FileTree.TryDelete(entry);
            }

            var pathChanged = _userPath.EnsureFirst(Paths.App);
            var legacy = _userPath.Remove(Paths.LegacyBin) | FileTree.TryDelete(Paths.LegacyBin);
            var cache = ExtractCache().Aggregate(false, (any, entry) => FileTree.TryDelete(entry) | any);
            FileTree.TryDeleteIfEmpty(Paths.Cache);
            DeleteOwnDownload();
            return new InstallResult(Paths.Exe, Paths.App, pathChanged, legacy, cache);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or PlatformNotSupportedForEnvException)
        {
            throw new SetupException($"Could not install to {Paths.App}: {exc.Message}", exc);
        }
    }

    /// <summary>
    /// When <c>setup update</c> started this install, the running exe is its download and is no longer needed. Doing it here
    /// rather than in the update script also covers updates started by Python versions, whose script leaves the exe behind.
    /// </summary>
    private void DeleteOwnDownload()
    {
        if (!UserPath.Same(Path.GetDirectoryName(_runningExe)!, Paths.Update))
        {
            return;
        }

        try
        {
            DeleteAfterExit([_runningExe!]);
        }
        catch (Exception exc) when (exc is SetupException or IOException or UnauthorizedAccessException)
        {
            // The install itself worked; the next update replaces the file.
        }
    }

    /// <summary>Delete files or folders once this process has exited (Windows cannot delete a running exe).</summary>
    private void DeleteAfterExit(IEnumerable<string> paths)
    {
        var script = Path.Combine(Path.GetTempPath(), $"fabric-tools-delete-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(script, HelperScript.DeletePaths);
        _runHelper(script, [Pid, .. paths]);
    }

    /// <summary>Copy first and swap by renaming, which works while the old exe runs and never leaves the folder without one.</summary>
    private static void ReplaceExe(string source, string target)
    {
        var incoming = target + ".new";
        string? previous = null;
        try
        {
            File.Copy(source, incoming, overwrite: true);
            if (File.Exists(target))
            {
                previous = $"{target}.{Guid.NewGuid():N}.old";
                File.Move(target, previous);
            }

            File.Move(incoming, target);
        }
        catch
        {
            FileTree.TryDelete(incoming);
            if (previous is not null && File.Exists(previous) && !File.Exists(target))
            {
                File.Move(previous, target);
            }

            throw;
        }
    }

    public UninstallResult Uninstall(bool deleteFiles = true)
    {
        try
        {
            var pathChanged = _userPath.Remove(Paths.App) | _userPath.Remove(Paths.LegacyBin);
            if (!deleteFiles)
            {
                return new UninstallResult(pathChanged, [], [], []);
            }

            List<string> deleted = [], scheduled = [], failed = [];
            foreach (var folder in new[] { Paths.App, Paths.LegacyBin, Paths.Cache, Paths.LegacyCache, Paths.Update }.Where(Directory.Exists))
            {
                // Windows cannot delete the exe that is running this command, so its folder has to wait.
                var ours = _runningExe is not null && UserPath.Same(Path.GetDirectoryName(_runningExe)!, folder);
                (ours ? scheduled : FileTree.TryDelete(folder) ? deleted : failed).Add(folder);
            }

            if (scheduled.Count > 0)
            {
                DeleteAfterExit(scheduled);
            }

            FileTree.TryDeleteIfEmpty(Paths.Root);
            return new UninstallResult(pathChanged, deleted, scheduled, failed);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or PlatformNotSupportedForEnvException)
        {
            throw new SetupException($"Could not uninstall: {exc.Message}", exc);
        }
    }

    /// <summary>Delete what Python exes unpacked. True when there was something; the update-check result stays.</summary>
    public bool Clean()
    {
        var entries = ExtractCache();
        var stuck = entries.Where(e => !FileTree.TryDelete(e)).ToList();
        FileTree.TryDeleteIfEmpty(Paths.Cache);
        return stuck.Count == 0
            ? entries.Count > 0
            : throw new SetupException($"Could not delete {string.Join(", ", stuck)}. Close other fabric-tools windows and try again.");
    }

    public SetupStatus Status()
    {
        if (ManagedByWinget)
        {
            var which = Which();
            return new SetupStatus(
                InstallState.Installed, AppVersion.Current, Path.GetDirectoryName(_runningExe)!, which is not null, which, ExtractCache().Count > 0, Winget: true);
        }

        var hasExe = File.Exists(Paths.Exe);
        var state = hasExe || File.Exists(Paths.Cmd) ? InstallState.Installed
            : FileTree.Children(Paths.App).Count > 0 ? InstallState.Incomplete
            : InstallState.NotInstalled;
        return new SetupStatus(
            state,
            (hasExe ? ExeVersion(Paths.Exe) : null) ?? AppVersion.Current,
            Paths.App,
            _userPath.Contains(Paths.App),
            Which(),
            ExtractCache().Count > 0);
    }

    /// <summary>Place the script that installs <paramref name="exe"/> once this process has exited, and start it.</summary>
    public void ScheduleInstall(string exe)
    {
        try
        {
            var script = Path.Combine(Paths.Update, "apply-update.ps1");
            File.WriteAllText(script, HelperScript.InstallUpdate);
            _runHelper(script, [Pid, exe]);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            throw new SetupException($"failed to schedule update install: {exc.Message}", exc);
        }
    }

    private static string Pid => Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private List<string> ExtractCache() =>
    [
        .. FileTree.Children(Paths.Cache).Where(e => Path.GetFileName(e) != UpdateCache.FileName),
        .. Directory.Exists(Paths.LegacyCache) ? [Paths.LegacyCache] : Array.Empty<string>(),
    ];

    /// <summary>
    /// Version stamped into an exe. The text form comes first because only it carries a <c>-hotfix.N</c> suffix.
    /// </summary>
    internal static string? ExeVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var numeric = $"{info.ProductMajorPart}.{info.ProductMinorPart}.{info.ProductBuildPart}.{info.ProductPrivatePart}";
            return new[] { info.ProductVersion, numeric == "0.0.0.0" ? null : numeric }
                .OfType<string>()
                .Select(v => ReleaseVersion.CompactWindows(v.Split('+')[0]))
                .FirstOrDefault(v => ReleaseVersion.TryParse(v) is not null);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What typing <c>fabric-tools</c> in this terminal would run.</summary>
    private string? Which()
    {
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        var extensions = (env("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries);
        return UserPath.Split(env("PATH") ?? string.Empty)
            .SelectMany(folder => extensions.Select(ext => Path.Combine(folder.Trim().Trim('"'), "fabric-tools" + ext.ToLowerInvariant())))
            .FirstOrDefault(File.Exists);
    }
}

/// <summary>Delete helpers that report instead of throwing.</summary>
internal static class FileTree
{
    public static List<string> Children(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? [.. Directory.EnumerateFileSystemEntries(folder)] : [];
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Delete a file or folder; true when it existed and is gone.</summary>
    public static bool TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
                return true;
            }

            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void TryDeleteIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && Children(folder).Count == 0)
        {
            try
            {
                Directory.Delete(folder);
            }
            catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
            {
                // Still in use; an empty folder does no harm.
            }
        }
    }
}

/// <summary>Windows PowerShell scripts for work that has to wait until this process has exited.</summary>
internal static class HelperScript
{
    private const string WaitForExit = """
        while (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue) {
          Start-Sleep -Milliseconds 500
        }

        """;

    /// <summary>Runs <c>setup install</c> of the downloaded exe; the log stays for a failed install.</summary>
    public const string InstallUpdate = """
        param(
          [Parameter(Mandatory = $true)][int] $WaitPid,
          [Parameter(Mandatory = $true)][string] $Exe
        )

        """ + WaitForExit + """
        & $Exe setup install *> (Join-Path $PSScriptRoot 'install.log')
        exit $LASTEXITCODE

        """;

    public const string DeletePaths = """
        param(
          [Parameter(Mandatory = $true)][int] $WaitPid,
          [Parameter(Mandatory = $true, ValueFromRemainingArguments = $true)][string[]] $Paths
        )

        """ + WaitForExit + """
        foreach ($path in $Paths) {
          for ($try = 0; $try -lt 10 -and (Test-Path -LiteralPath $path); $try++) {
            Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $path) { Start-Sleep -Milliseconds 500 }
          }
        }
        Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue

        """;

    /// <summary>Start a script with no console window.</summary>
    public static void Start(string script, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        foreach (var arg in (string[])["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, .. args])
        {
            start.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception exc)
        {
            throw new SetupException($"failed to start Windows PowerShell: {exc.Message}", exc);
        }
    }
}
