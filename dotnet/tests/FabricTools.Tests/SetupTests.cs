using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using FabricTools.Cli;
using FabricTools.Cli.Commands;
using FabricTools.Platform;
using FabricTools.Setup;
using FabricTools.Ui;

namespace FabricTools.Tests;

/// <summary>Ports test_update_check.py and the parts of test_path_setup.py that apply to a single-file exe.</summary>
[Collection(SerialConsoleTests.Name)]
public sealed class SetupTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 9, 10);

    private readonly TempDir _tmp = new();
    private readonly FakePath _path = new();
    private readonly SetupPaths _paths;
    private readonly List<(string Script, IReadOnlyList<string> Args)> _helpers = [];
    private string? _env;
    private string? _running;

    public SetupTests() => _paths = new SetupPaths(_tmp.Combine("fabric-tools"));

    public void Dispose()
    {
        SetupCommand.Context = null;
        _tmp.Dispose();
    }

    private sealed class FakePath : IUserPathStore
    {
        public string Value { get; set; } = string.Empty;

        public string Read() => Value;

        public void Write(string value) => Value = value;
    }

    private Installer NewInstaller(string? runningExe = null) =>
        new(_paths, _path, runningExe ?? _tmp.Write("download/fabric-tools.exe", "new exe"), (s, a) => _helpers.Add((s, a)), _ => null);

    private string Put(string relative, string text = "x") => _tmp.Write(Path.Combine("fabric-tools", relative), text);

    private static JsonObject Release(string tag, bool draft = false, bool prerelease = false, bool asset = true) => new()
    {
        ["tag_name"] = tag,
        ["html_url"] = $"https://example/{tag}",
        ["draft"] = draft,
        ["prerelease"] = prerelease,
        ["assets"] = asset
            ? new JsonArray(
                new JsonObject { ["name"] = "other.zip", ["browser_download_url"] = "https://example/other.zip" },
                new JsonObject { ["name"] = "fabric-tools.exe", ["browser_download_url"] = "https://example/fabric-tools.exe" })
            : [],
    };

    private static JsonObject ZipRelease(string tag)
    {
        var release = Release(tag);
        release["assets"]!.AsArray().Add(new JsonObject
        {
            ["name"] = "fabric-tools.zip",
            ["browser_download_url"] = "https://example/fabric-tools.zip",
        });
        return release;
    }

    private static byte[] Zip(string entryName)
    {
        using var buffer = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var entry = archive.CreateEntry(entryName).Open();
            entry.Write("zipped exe"u8);
        }

        return buffer.ToArray();
    }

    private static MockHttp GitHub(params JsonObject[] releases) => new(request =>
        request.Path.EndsWith("/releases", StringComparison.Ordinal)
            ? MockHttp.Respond(200, new JsonArray([.. releases.Select(r => r.DeepClone())]))
            : MockHttp.Bytes(200, "release exe"u8.ToArray()));

    private (int Code, string Text) Invoke(HttpMessageHandler http, string? input, params string[] args)
    {
        SetupCommand.Context = new SetupContext
        {
            MakeInstaller = () => NewInstaller(_running),
            Http = http,
            Cache = new UpdateCache(_tmp.Combine("check.json")),
            GetEnv = name => name == _env ? "1" : null,
        };
        using var scope = new ConsoleScope(input);
        using var output = new StringWriter();
        var code = CliApp.Invoke(args, output, output, _ => null);
        return (code, Echo.StripAnsi(output + scope.Out.Output + scope.Err.Output));
    }

    private static UpdateCheckResult Result(string latest, bool prerelease = false) =>
        new("0.2.0", latest, latest != "0.2.0", "https://example/release", "v" + latest, prerelease);

    [Fact]
    public void VersionsOrder()
    {
        string[] ordered = ["0.9.9", "1.0.0-pre.1", "1.0.0-rc.2", "1.0.0", "1.0.0-hotfix.1", "v1.0.0-hotfix.2", "1.0.1", "1.10.0"];
        for (var i = 1; i < ordered.Length; i++)
        {
            Assert.True(ReleaseVersion.IsNewer(ordered[i], ordered[i - 1]), $"{ordered[i]} > {ordered[i - 1]}");
            Assert.False(ReleaseVersion.IsNewer(ordered[i - 1], ordered[i]));
        }

        Assert.False(ReleaseVersion.IsNewer("1.0", "1.0.0"));
        Assert.Null(ReleaseVersion.TryParse("latest"));
        Assert.Throws<UpdateCheckException>(() => ReleaseVersion.Parse(""));
        Assert.Equal("0.3.0", ReleaseVersion.CompactWindows("0.3.0.0"));
        Assert.Equal("0.3.0.1", ReleaseVersion.CompactWindows("0.3.0.1"));
    }

    [Fact]
    public void CheckPicksTheNewestStableOrHotfixRelease()
    {
        var http = GitHub(
            Release("latest"), Release("v0.3.0"), Release("v0.3.0-hotfix.1"), Release("v0.4.0-pre.1", prerelease: true), Release("v9.0.0", draft: true));
        var result = UpdateCheck.Check("0.2.0", http);
        Assert.Equal(("0.2.0", "0.3.0-hotfix.1", true), (result.Current, result.Latest, result.UpdateAvailable));
        Assert.Equal("https://example/fabric-tools.exe", result.AssetUrl);
        Assert.Equal("https://example/v0.3.0-hotfix.1", result.ReleaseUrl);
        Assert.False(UpdateCheck.Check("0.3.0-hotfix.1", http).UpdateAvailable);
    }

    [Fact]
    public void CheckErrors()
    {
        string Error(MockHttp http) => Assert.Throws<UpdateCheckException>(() => UpdateCheck.Check("0.2.0", http)).Message;
        Assert.Contains("no GitHub releases", Error(GitHub()), StringComparison.Ordinal);
        Assert.Contains("no GitHub releases", Error(GitHub(Release("v1.0.0-rc.1"))), StringComparison.Ordinal);
        Assert.Contains("no GitHub releases", Error(new MockHttp(_ => MockHttp.Respond(404))), StringComparison.Ordinal);
        Assert.Contains("HTTP 500", Error(new MockHttp(_ => MockHttp.Text(500, "boom"))), StringComparison.Ordinal);
        Assert.Contains("not JSON", Error(new MockHttp(_ => MockHttp.Text(200, "<html>"))), StringComparison.Ordinal);
        Assert.Contains("failed to reach GitHub", Error(new MockHttp(_ => throw new HttpRequestException("no route"))), StringComparison.Ordinal);
        Assert.True(Assert.Throws<UpdateCheckException>(
            () => UpdateCheck.Check("0.2.0", new MockHttp(_ => throw new TaskCanceledException()))).TimedOut);
    }

    [Fact]
    public void DownloadReplacesOnlyWhenComplete()
    {
        var target = _tmp.Write("dl/fabric-tools.exe", "old");
        Assert.Throws<UpdateCheckException>(() => UpdateCheck.Download("https://example/x", target, new MockHttp(_ => MockHttp.Text(500, "no"))));
        Assert.Equal("old", File.ReadAllText(target));
        var seen = new List<int>();
        UpdateCheck.Download("https://example/x", target, GitHub(), seen.Add);
        Assert.Equal("release exe", File.ReadAllText(target));
        Assert.Equal([100], seen);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target)!));
    }

    [Fact]
    public void ZipIsPreferredAndUnpacked()
    {
        Assert.Equal("https://example/fabric-tools.zip", UpdateCheck.Check("0.2.0", GitHub(ZipRelease("v0.3.0"))).AssetUrl);

        var target = _tmp.Write("dl/fabric-tools.exe", "old");
        void Get(byte[] body) => UpdateCheck.DownloadExe("https://example/fabric-tools.zip", target, new MockHttp(_ => MockHttp.Bytes(200, body)));
        Assert.Contains("failed to unzip", Assert.Throws<UpdateCheckException>(() => Get("not a zip"u8.ToArray())).Message, StringComparison.Ordinal);
        Assert.Contains("has no fabric-tools.exe", Assert.Throws<UpdateCheckException>(() => Get(Zip("other.exe"))).Message, StringComparison.Ordinal);
        Assert.Equal("old", File.ReadAllText(target));
        Get(Zip("fabric-tools.exe"));
        Assert.Equal("zipped exe", File.ReadAllText(target));
        Assert.Equal([target], Directory.GetFiles(Path.GetDirectoryName(target)!));
    }

    [Fact]
    public void NoticeText()
    {
        var notice = BackgroundUpdateCheck.Notice(Result("0.3.0", prerelease: true), "0.2.0");
        Assert.Equal(
            "Update available: 0.3.0 (you have 0.2.0).\nPre-release may include breaking CLI changes — review release notes.\n"
            + "Run: fabric-tools setup update\nhttps://example/release",
            notice);
        Assert.Null(BackgroundUpdateCheck.Notice(Result("0.2.0"), "0.2.0"));
        Assert.Contains(
            "\nRun: winget upgrade filcuk.fabric-tools\n", BackgroundUpdateCheck.Notice(Result("0.3.0"), "0.2.0", winget: true), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\WinGet\Packages\filcuk.fabric-tools_Microsoft.Winget.Source_8wekyb3d8bbwe\fabric-tools.exe", true)]
    [InlineData(@"C:\Program Files\WinGet\Packages\filcuk.fabric-tools_Microsoft.Winget.Source_8wekyb3d8bbwe\fabric-tools.exe", true)]
    [InlineData("c:/users/me/appdata/local/microsoft/winget/packages/FILCUK.FABRIC-TOOLS_src/fabric-tools.exe", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\WinGet\Packages\other.fabric-tools_src\fabric-tools.exe", false)]
    [InlineData(@"C:\Users\me\AppData\Local\fabric-tools\app\fabric-tools.exe", false)]
    [InlineData(null, false)]
    public void WingetPathsAreRecognised(string? exe, bool expected) => Assert.Equal(expected, WingetInstall.IsWingetPath(exe));

    private string WingetExe() =>
        _tmp.Write(@"WinGet\Packages\filcuk.fabric-tools_Microsoft.Winget.Source_8wekyb3d8bbwe\fabric-tools.exe", "winget exe");

    [Theory]
    [InlineData("install", "winget upgrade filcuk.fabric-tools")]
    [InlineData("uninstall", "winget uninstall filcuk.fabric-tools")]
    [InlineData("update", "winget upgrade filcuk.fabric-tools")]
    public void WingetInstallRefusesSetupChanges(string action, string hint)
    {
        _running = WingetExe();
        var http = GitHub(Release("v99.0.0"));
        var (code, text) = Invoke(http, "y\n", "setup", action);
        Assert.Equal(ExitCodes.User, code);
        var flat = string.Join(' ', text.Split(['│', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("installed by winget", flat, StringComparison.Ordinal);
        Assert.Contains(hint, flat, StringComparison.Ordinal);
        Assert.Empty(http.Requests);
        Assert.Empty(_helpers);
        Assert.False(Directory.Exists(_paths.Root));
    }

    [Fact]
    public void WingetInstallStillChecksAndShowsStatus()
    {
        _running = WingetExe();
        Assert.Equal(ExitCodes.User, Invoke(GitHub(Release("v99.0.0")), null, "setup", "update", "--check").Code);
        var status = Invoke(GitHub(Release("v0.1.0")), null, "setup", "status");
        Assert.Equal(ExitCodes.Ok, status.Code);
        Assert.Contains("Status  installed (winget)", status.Text, StringComparison.Ordinal);
        Assert.Contains($"Install  {Path.GetDirectoryName(_running)}", status.Text, StringComparison.Ordinal);
    }

    private BackgroundUpdateCheck Background(Func<UpdateCheckResult> check, string current = "0.2.0") =>
        new(new UpdateCache(_tmp.Combine("check.json")), check, current, Today, name => name == _env ? "1" : null);

    [Fact]
    public void SameDayResultSkipsTheNetworkAndFollowsTheRunningVersion()
    {
        new UpdateCache(_tmp.Combine("check.json")).Save(Result("0.3.0"), Today);
        static UpdateCheckResult Boom() => throw new InvalidOperationException("network");
        var background = Background(Boom);
        background.Start();
        Assert.Null(background.Running);
        Assert.Contains("0.3.0", background.ConsumeNotice(), StringComparison.Ordinal);
        Assert.Null(background.ConsumeNotice());

        // Updated since the check was stored.
        var updated = Background(Boom, "0.3.0");
        updated.Start();
        Assert.Null(updated.ConsumeNotice());
    }

    [Fact]
    public async Task NextDayChecksAgainAndStoresTheResult()
    {
        var cache = new UpdateCache(_tmp.Combine("check.json"));
        cache.Save(Result("0.2.0"), Today.AddDays(-1));
        var background = Background(() => Result("0.3.0"));
        background.Start();
        await background.Running!;
        Assert.Contains("0.3.0", background.ConsumeNotice(), StringComparison.Ordinal);
        Assert.Equal("0.3.0", cache.Load(Today)!.Latest);
    }

    [Fact]
    public async Task FailedOrDisabledChecksStaySilent()
    {
        var background = Background(() => throw new UpdateCheckException("offline"));
        background.Start();
        await background.Running!;
        Assert.Null(background.ConsumeNotice());
        Assert.False(File.Exists(_tmp.Combine("check.json")));

        _env = EnvInfo.DisableUpdateCheckEnv;
        var disabled = Background(() => Result("0.3.0"));
        disabled.Start();
        Assert.Null(disabled.Running);
    }

    [Fact]
    public void NoticeFollowsCommandsButNotHelpOrSetup()
    {
        new UpdateCache(_tmp.Combine("check.json")).Save(Result("0.3.0"), Today);
        string Run(params string[] args)
        {
            SetupCommand.Context = new SetupContext { MakeInstaller = () => NewInstaller() };
            using var scope = new ConsoleScope();
            using var output = new StringWriter();
            CliApp.Invoke(args, output, output, _ => null, Background(() => Result("0.3.0")));
            return Echo.StripAnsi(output.ToString());
        }

        Assert.Contains("Update available: 0.3.0", Run("manifest", "list"), StringComparison.Ordinal);
        Assert.DoesNotContain("Update available", Run("manifest", "list", "--help"), StringComparison.Ordinal);
        Assert.DoesNotContain("Update available", Run("--version"), StringComparison.Ordinal);
        Assert.DoesNotContain("Update available", Run("setup", "clean"), StringComparison.Ordinal);
    }

    [Fact]
    public void PathEntriesKeepVariablesAndOrder()
    {
        _path.Value = @"%USERPROFILE%\bin;C:\Tools;;c:\apps\FT\;C:\Other";
        Assert.True(_path.EnsureFirst(@"C:\Apps\ft"));
        Assert.Equal(@"C:\Apps\ft;%USERPROFILE%\bin;C:\Tools;C:\Other", _path.Value);
        Assert.False(_path.EnsureFirst(@"C:\Apps\ft"));
        Assert.True(_path.Remove(@"C:/apps/ft/"));
        Assert.False(_path.Remove(@"C:\Apps\ft"));
        Assert.Equal(@"%USERPROFILE%\bin;C:\Tools;C:\Other", _path.Value);
        Assert.True(UserPath.Same(@"%SystemRoot%\x", Environment.ExpandEnvironmentVariables(@"%SystemRoot%\x")));
    }

    [Fact]
    public void InstallReplacesAPythonBuildAndKeepsTheCheckResult()
    {
        Put("app/fabric-tools.exe", "python exe");
        Put("app/_ctypes.pyd");
        Put("app/certifi/cacert.pem");
        Put("bin/fabric-tools.exe");
        Put("cache/0.7.0.0/python311.dll");
        Put("fabric-tools/0.5.0/x.dll");
        var check = Put("cache/update-check.json", "{}");
        var signIn = Put("msal-auth-record.json", "{}");
        _path.Value = $@"C:\Tools;{_paths.LegacyBin}";

        var result = NewInstaller().Install();
        Assert.Equal(new InstallResult(_paths.Exe, _paths.App, true, true, true), result);
        Assert.Equal([_paths.Exe], Directory.GetFileSystemEntries(_paths.App));
        Assert.Equal("new exe", File.ReadAllText(_paths.Exe));
        Assert.Equal($@"{_paths.App};C:\Tools", _path.Value);
        Assert.True(File.Exists(check));
        Assert.True(File.Exists(signIn));
        Assert.False(Directory.Exists(_paths.LegacyBin) || Directory.Exists(_paths.LegacyCache));

        Assert.Equal(new InstallResult(_paths.Exe, _paths.App, false, false, false), NewInstaller(_paths.Exe).Install());
        Assert.Equal("new exe", File.ReadAllText(_paths.Exe));
    }

    [Fact]
    public void InstallWorksWhileTheOldExeRuns()
    {
        Directory.CreateDirectory(_paths.App);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), _paths.Exe);
        using var running = Process.Start(new ProcessStartInfo(_paths.Exe, "-n 60 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            NewInstaller().Install();
            Assert.Equal("new exe", File.ReadAllText(_paths.Exe));
        }
        finally
        {
            running.Kill();
            running.WaitForExit();
        }

        NewInstaller().Install();
        Assert.Equal([_paths.Exe], Directory.GetFileSystemEntries(_paths.App));
    }

    [Fact]
    public void FailedInstallKeepsTheOldExe()
    {
        Put("app/fabric-tools.exe", "old");
        Assert.Throws<SetupException>(() => NewInstaller(_tmp.Combine("missing.exe")).Install());
        Assert.Equal("old", File.ReadAllText(_paths.Exe));
        Assert.Empty(_path.Value);
        Assert.Contains("development build", Assert.Throws<SetupException>(() => new Installer(_paths, _path).Install()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UninstallRemovesFilesOrOnlyPath()
    {
        NewInstaller().Install();
        var kept = NewInstaller().Uninstall(deleteFiles: false);
        Assert.True(kept.PathChanged);
        Assert.True(File.Exists(_paths.Exe));

        var result = NewInstaller().Uninstall();
        Assert.False(result.PathChanged);
        Assert.Equal([_paths.App], result.Deleted);
        Assert.False(Directory.Exists(_paths.Root));
        Assert.Empty(_helpers);
    }

    [Fact]
    public void UninstallFromTheInstalledExeFinishesAfterExit()
    {
        NewInstaller().Install();
        var result = NewInstaller(_paths.Exe).Uninstall();
        Assert.Equal([_paths.App], result.Scheduled);
        var (script, args) = Assert.Single(_helpers);
        try
        {
            Assert.True(File.Exists(_paths.Exe));
            Assert.Equal(0, RunScript(script, ["2147483646", .. args.Skip(1)]));
            Assert.False(Directory.Exists(_paths.App));
            Assert.False(File.Exists(script));
        }
        finally
        {
            File.Delete(script);
        }
    }

    [Fact]
    public void UpdateScriptWaitsThenInstalls()
    {
        Directory.CreateDirectory(_paths.Update);
        var exe = _tmp.Write("fabric-tools/update/fake exe.cmd", "@echo off\r\necho got %*\r\nexit /b 0\r\n");
        NewInstaller().ScheduleInstall(exe);
        var (script, args) = Assert.Single(_helpers);
        Assert.Equal([Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), exe], args);
        using var waitFor = Process.Start(new ProcessStartInfo("ping", "-n 2 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        Assert.Equal(0, RunScript(script, [waitFor.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), exe]));
        Assert.True(waitFor.HasExited);
        Assert.Contains("got setup install", File.ReadAllText(Path.Combine(_paths.Update, "install.log")), StringComparison.Ordinal);
    }

    /// <summary>Python 0.7.0 runs <c>setup install</c> of its download the same way, and never deletes it.</summary>
    [Fact]
    public void InstallFromTheUpdateFolderDeletesTheDownloadAfterExit()
    {
        var download = Put("update/fabric-tools.exe", "new exe");
        var log = Put("update/install.log");
        NewInstaller(download).Install();
        Assert.Equal("new exe", File.ReadAllText(_paths.Exe));
        Assert.True(File.Exists(download));
        var (script, args) = Assert.Single(_helpers);
        try
        {
            Assert.Equal(download, Assert.Single(args.Skip(1)));
            Assert.Equal(0, RunScript(script, ["2147483646", .. args.Skip(1)]));
            Assert.False(File.Exists(download));
            Assert.True(File.Exists(log) && File.Exists(_paths.Exe));
            Assert.False(File.Exists(script));
        }
        finally
        {
            File.Delete(script);
        }

        // A failing helper must not fail the install.
        Put("update/fabric-tools.exe", "newer exe");
        new Installer(_paths, _path, download, (path, _) =>
        {
            File.Delete(path);
            throw new SetupException("no PowerShell");
        }).Install();
        Assert.Equal("newer exe", File.ReadAllText(_paths.Exe));
    }

    private static int RunScript(string script, IEnumerable<string> args)
    {
        using var process = Process.Start(new ProcessStartInfo(
            "powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, .. args])
        { CreateNoWindow = true })!;
        Assert.True(process.WaitForExit(30_000));
        return process.ExitCode;
    }

    [Fact]
    public void StatusStatesAndVersion()
    {
        Assert.Equal(InstallState.NotInstalled, NewInstaller().Status().State);
        Put("app/_ctypes.pyd");
        Assert.Equal(InstallState.Incomplete, NewInstaller().Status().State);
        Put("app/fabric-tools.exe", "no version resource");
        Put("cache/update-check.json", "{}");
        var status = NewInstaller().Status();
        Assert.Equal((InstallState.Installed, AppVersion.Current, false, false), (status.State, status.Version, status.OnUserPath, status.CachePresent));
        Put("cache/0.7.0.0/x.dll");
        Assert.True(NewInstaller().Status().CachePresent);
        Assert.NotNull(Installer.ExeVersion(Path.Combine(Environment.SystemDirectory, "PING.EXE")));
        Assert.Null(Installer.ExeVersion(_tmp.Combine("missing.exe")));
    }

    [Fact]
    public void StatusCommandShowsUpdateResult()
    {
        NewInstaller().Install();
        var newer = Invoke(GitHub(Release("v99.0.0")), null, "setup", "status");
        Assert.Equal(ExitCodes.Ok, newer.Code);
        Assert.Contains(" Status  installed", newer.Text, StringComparison.Ordinal);
        Assert.Contains($"Version  {AppVersion.Current} < 99.0.0", newer.Text, StringComparison.Ordinal);
        Assert.Contains("PATH  registered (open a new terminal if fabric-tools is not found)", newer.Text, StringComparison.Ordinal);
        Assert.Contains("(up to date)", Invoke(GitHub(Release("v0.1.0")), null, "setup", "status").Text, StringComparison.Ordinal);
        Assert.Contains("(update check failed)", Invoke(new MockHttp(_ => MockHttp.Respond(500)), null, "setup", "status").Text, StringComparison.Ordinal);
        _env = EnvInfo.DisableUpdateCheckEnv;
        Assert.DoesNotContain("(up", Invoke(new MockHttp(_ => throw new InvalidOperationException()), null, "setup", "status").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusCommandShowsWhyTheCheckFailed()
    {
        NewInstaller().Install();
        var reset = DateTimeOffset.UtcNow.AddMinutes(30);
        var limited = Invoke(
            new MockHttp(_ => MockHttp.Respond(
                403,
                new JsonObject { ["message"] = "API rate limit exceeded for 203.0.113.7." },
                ("x-ratelimit-remaining", "0"),
                ("x-ratelimit-reset", reset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)))),
            null,
            "setup",
            "status");
        Assert.Contains("(update check failed)", limited.Text, StringComparison.Ordinal);
        Assert.Contains(
            $"Update check: GitHub API rate limit reached for this network; resets at {reset.ToLocalTime():HH:mm}",
            limited.Text,
            StringComparison.Ordinal);

        var error = Invoke(
            new MockHttp(_ => MockHttp.Respond(403, new JsonObject { ["message"] = "Forbidden by proxy" })), null, "setup", "status");
        Assert.Contains("Update check: GitHub API error HTTP 403: Forbidden by proxy", error.Text, StringComparison.Ordinal);

        var offline = Invoke(
            new MockHttp(_ => throw new HttpRequestException("SSL failed", new IOException("certificate chain untrusted"))),
            null,
            "setup",
            "status");
        Assert.Contains("Update check: failed to reach GitHub: SSL failed (certificate chain untrusted)", offline.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void UpdateCheckCommandExitCodes()
    {
        var newer = Invoke(GitHub(Release("v99.0.0")), null, "setup", "update", "--check");
        Assert.Equal(ExitCodes.User, newer.Code);
        Assert.Contains("A newer release is available.", newer.Text, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Ok, Invoke(GitHub(Release("v0.1.0")), null, "setup", "update", "-c").Code);
        Assert.Equal(ExitCodes.Api, Invoke(new MockHttp(_ => throw new HttpRequestException("x")), null, "setup", "update", "-c").Code);
        Assert.Empty(_helpers);
    }

    [Fact]
    public void UpdateDownloadsAndSchedules()
    {
        Assert.Equal(ExitCodes.User, Invoke(GitHub(Release("v99.0.0")), "n\n", "setup", "update").Code);
        Assert.Equal(ExitCodes.User, Invoke(GitHub(Release("v99.0.0", asset: false)), null, "setup", "update", "-s").Code);
        Assert.Equal(ExitCodes.Ok, Invoke(GitHub(Release("v0.1.0")), null, "setup", "update", "-s").Code);
        Assert.Empty(_helpers);

        var (code, text) = Invoke(GitHub(Release("v99.0.0")), "y\n", "setup", "update");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Download and install fabric-tools v99.0.0", text, StringComparison.Ordinal);
        Assert.Contains("Update scheduled", text, StringComparison.Ordinal);
        Assert.Equal("release exe", File.ReadAllText(Path.Combine(_paths.Update, "fabric-tools.exe")));
        Assert.Single(_helpers);
    }

    [Theory]
    [InlineData("install")]
    [InlineData("uninstall")]
    [InlineData("clean")]
    [InlineData("update")]
    public void ReadOnlyBlocksChanges(string action)
    {
        _env = ReadOnlyGuard.ReadOnlyEnv;
        var http = GitHub(Release("v99.0.0"));
        var (code, text) = Invoke(http, null, "setup", action);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains($"Refusing setup {action}", text, StringComparison.Ordinal);
        Assert.Empty(http.Requests);
        Assert.False(Directory.Exists(_paths.Root));
    }

    [Fact]
    public void CleanRemovesOnlyUnpackedFiles()
    {
        Assert.Contains("No onefile extract cache found.", Invoke(GitHub(), null, "setup", "clean").Text, StringComparison.Ordinal);
        Put("cache/0.7.0.0/x.dll");
        var check = Put("cache/update-check.json", "{}");
        Assert.Contains("Removed onefile extract cache.", Invoke(GitHub(), null, "setup", "clean").Text, StringComparison.Ordinal);
        Assert.Equal([check], Directory.GetFileSystemEntries(_paths.Cache));

        using var open = new FileStream(Put("cache/0.7.0.0/x.dll"), FileMode.Open, FileAccess.Read, FileShare.None);
        var stuck = Invoke(GitHub(), null, "setup", "clean");
        Assert.Equal(ExitCodes.User, stuck.Code);
        Assert.Contains("Could not delete", stuck.Text, StringComparison.Ordinal);
    }
}
