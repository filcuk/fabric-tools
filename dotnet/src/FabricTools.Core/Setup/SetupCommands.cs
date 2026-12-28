using FabricTools.Sync;
using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools.Setup;

/// <summary>What the <c>setup</c> commands work with; tests replace the parts that reach outside the process.</summary>
public sealed class SetupContext
{
    public Func<Installer> MakeInstaller { get; init; } = () => new Installer(SetupPaths.FromEnvironment());

    public HttpMessageHandler? Http { get; init; }

    public UpdateCache? Cache { get; init; }

    public Func<string, string?>? GetEnv { get; init; }

    internal void SaveCheck(UpdateCheckResult result) =>
        (Cache ?? UpdateCache.Default(GetEnv)).Save(result, DateOnly.FromDateTime(DateTime.Today));
}

/// <summary><c>setup</c> command bodies (mirrors <c>cli/commands/setup.py</c> and <c>setup_status.py</c>).</summary>
public static class SetupCommands
{
    private const string Checking = "checking for updates";

    public static int Install(SetupContext context) => Run(context, "install", () =>
    {
        var installer = context.MakeInstaller();
        EnsureNotWinget(installer, "it is already on your PATH; update with: " + WingetInstall.Upgrade);
        var result = installer.Install();
        Echo.Line($"Installed launcher: {result.Launcher}", Palette.Ok);
        Echo.Line($"Install directory: {result.Directory}");
        if (result.PathChanged)
        {
            Echo.Line("Registered install directory on your user PATH.", Palette.Ok);
        }
        else
        {
            Echo.Line("Install directory was already on your user PATH.");
        }

        if (result.LegacyRemoved)
        {
            Echo.Line("Removed previous install under fabric-tools\\bin.");
        }

        if (result.CacheRemoved)
        {
            Echo.Line("Removed onefile extract cache.");
        }

        Prose.EchoHint("Open a new terminal (restart your IDE if needed), then run: fabric-tools --help");
        return ExitCodes.Ok;
    });

    public static int Uninstall(SetupContext context, bool keepFiles) => Run(context, "uninstall", () =>
    {
        var installer = context.MakeInstaller();
        EnsureNotWinget(installer, "remove it with: " + WingetInstall.Uninstall);
        var result = installer.Uninstall(deleteFiles: !keepFiles);
        if (result.PathChanged)
        {
            Echo.Line("Removed install directory from your user PATH.", Palette.Ok);
        }
        else
        {
            Echo.Line("Install directory was not present on your user PATH.");
        }

        if (result.Deleted.Count > 0)
        {
            Echo.Line($"Deleted: {string.Join(", ", result.Deleted)}");
        }

        if (result.Scheduled.Count > 0)
        {
            Echo.Line($"Deleting after this process exits: {string.Join(", ", result.Scheduled)}");
        }

        Echo.Line("Open a new terminal for PATH changes to take effect.");
        return result.Failed.Count == 0
            ? ExitCodes.Ok
            : throw new SetupException($"Could not delete {string.Join(", ", result.Failed)}. Close other fabric-tools windows and try again.");
    });

    public static int Clean(SetupContext context) => Run(context, "clean", () =>
    {
        if (context.MakeInstaller().Clean())
        {
            Echo.Line("Removed onefile extract cache.", Palette.Ok);
        }
        else
        {
            Echo.Line("No onefile extract cache found.");
        }

        return ExitCodes.Ok;
    });

    /// <summary><c>setup update --check</c>: exit 1 when a newer release exists.</summary>
    public static int CheckForUpdate(SetupContext context) => Run(context, null, () =>
    {
        var result = Check(context);
        Echo.Line($"Current version: {result.Current}");
        Echo.Line($"Latest release:  {result.Latest} ({result.TagName}){(result.Prerelease ? " [pre-release]" : string.Empty)}");
        if (!result.UpdateAvailable)
        {
            Echo.Line("You are up to date.");
            return ExitCodes.Ok;
        }

        Echo.Line("A newer release is available.", Palette.Ok);
        if (result.ReleaseUrl is not null)
        {
            Echo.Line(result.ReleaseUrl);
        }

        return ExitCodes.User;
    });

    /// <summary>Download the newest release; a helper installs it once this process has exited.</summary>
    public static int Update(SetupContext context, bool silent) => Run(context, "update", () =>
    {
        var installer = context.MakeInstaller();
        EnsureNotWinget(installer, "update with: " + WingetInstall.Upgrade);
        var result = Check(context);
        context.SaveCheck(result);
        if (!result.UpdateAvailable)
        {
            Echo.Line($"Current version: {result.Current}");
            Echo.Line("You are up to date.");
            return ExitCodes.Ok;
        }

        if (result.AssetUrl is null)
        {
            throw new SetupException($"Release {result.TagName} has no {UpdateCheck.ReleaseZipName} or {UpdateCheck.ReleaseExeName} download asset.");
        }

        var label = result.TagName + (result.Prerelease ? " [pre-release]" : string.Empty);
        Prompts.ConfirmOrAbort($"Download and install fabric-tools {label} (current {result.Current})?", silent, remote: false);
        var exe = Path.Combine(installer.Paths.Update, SetupPaths.ExeName);
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("setup", "downloading", result.TagName)))
        {
            UpdateCheck.DownloadExe(result.AssetUrl, exe, context.Http, percent => ActivityStatus.SetPercent(percent));
        }

        installer.ScheduleInstall(exe);
        Echo.Line("Update scheduled — this process will exit; install continues in the background.", Palette.Ok);
        Echo.Line($"Downloaded: {exe}");
        Prose.EchoHint("Open a new terminal afterward, then run: fabric-tools --version");
        return ExitCodes.Ok;
    });

    /// <summary>Key / value status; on a terminal it shows at once and only the Version row waits for GitHub.</summary>
    public static int Status(SetupContext context) => Run(context, null, () =>
    {
        var status = context.MakeInstaller().Status();
        if (BackgroundUpdateCheck.IsDisabled(context.GetEnv))
        {
            PrintLines(StatusLines(status, VersionValue(status.Version, null, null), null));
        }
        else if (IsLiveTerminal())
        {
            var check = Task.Run(() => StatusCheck(context, status.Version));
            var frame = 0;
            ShowLive(status, check, () => LiveSpinner.Frames[frame++ % LiveSpinner.Frames.Length]);
        }
        else
        {
            var check = StatusCheck(context, status.Version);
            PrintLines(StatusLines(status, VersionValue(status.Version, check.Result, check.Note), check.Detail));
        }

        if (status is { State: InstallState.Installed, CachePresent: true })
        {
            Echo.Line(string.Empty);
            Echo.Markup(Styled("Cache is left over from the Python version. Clear with: ", Palette.Dim) + Styled("fabric-tools setup clean", Palette.Id));
        }

        return ExitCodes.Ok;
    });

    private static void ShowLive(SetupStatus status, Task<StatusCheckResult> check, Func<string> nextFrame)
    {
        Markup Block(string version, string? detail = null) => new(string.Join('\n', StatusLines(status, version, detail)));
        string Waiting() => $"{Styled(status.Version, Palette.Ok)} {Styled(nextFrame() + " checking…", Palette.Dim)}";

        Consoles.Out.Live(Block(Waiting())).Start(live =>
        {
            while (!check.Wait(80))
            {
                live.UpdateTarget(Block(Waiting()));
            }

            var done = check.Result;
            live.UpdateTarget(Block(VersionValue(status.Version, done.Result, done.Note), done.Detail));
        });
    }

    /// <summary>Check outcome for the Version row; <c>Detail</c> is the reason a check failed (shown dim below the rows).</summary>
    private sealed record StatusCheckResult(UpdateCheckResult? Result, string? Note, string? Detail);

    private static StatusCheckResult StatusCheck(SetupContext context, string version)
    {
        try
        {
            var result = UpdateCheck.Check(version, context.Http);
            context.SaveCheck(result);
            return new(result, null, null);
        }
        catch (UpdateCheckException exc)
        {
            return exc.TimedOut
                ? new(null, "update check timeout", null)
                : new(null, "update check failed", exc.Message);
        }
    }

    private static string VersionValue(string version, UpdateCheckResult? result, string? note) => result switch
    {
        { UpdateAvailable: true } => Styled($"{version} < {result.Latest}", Palette.Warn),
        not null => Styled($"{version} (up to date)", Palette.Ok),
        _ when note is not null => Styled($"{version} ({note})", Palette.Warn),
        _ => Styled(version, Palette.Ok),
    };

    private static List<string> StatusLines(SetupStatus status, string version, string? detail)
    {
        var (state, style) = status.State switch
        {
            InstallState.Installed when status.Winget => ("installed (winget)", Palette.Ok),
            InstallState.Installed => ("installed", Palette.Ok),
            InstallState.Incomplete => ("incomplete", Palette.Warn),
            _ => ("not installed", Palette.Error),
        };
        var path = !status.OnUserPath ? Styled("not registered", Palette.Error)
            : Styled("registered", Palette.Ok) + (status.Which is not null
                ? Markup.Escape($" → {status.Which}")
                : $" (open a new terminal if {Styled("fabric-tools", Palette.Id)} is not found)");
        (string Key, string Value)[] rows =
        [
            ("Status", Styled(state, style)),
            ("Version", version),
            ("Install", Markup.Escape(status.InstallDirectory)),
            ("PATH", path),
            ("Cache", status.CachePresent ? Styled("yes", Palette.Warn) : Styled("no", Palette.Ok)),
        ];
        var width = rows.Max(r => r.Key.Length);
        var lines = rows.Select(r => $"{Styled(r.Key.PadLeft(width), Palette.Dim)}  {r.Value}").ToList();
        if (detail is not null)
        {
            lines.Add(string.Empty);
            lines.Add(Styled($"Update check: {detail}", Palette.Dim));
        }

        return lines;
    }

    /// <summary>A winget install must stay winget's: a second copy from <c>setup</c> would shadow it on PATH.</summary>
    private static void EnsureNotWinget(Installer installer, string hint)
    {
        if (installer.ManagedByWinget)
        {
            throw new SetupException($"This fabric-tools was installed by winget; {hint}");
        }
    }

    private static void PrintLines(List<string> lines) => lines.ForEach(line => Echo.Markup(line));

    private static string Styled(string text, Style style) => $"[{style.ToMarkup()}]{Markup.Escape(text)}[/]";

    private static bool IsLiveTerminal() =>
        ReferenceEquals(Consoles.Out, Consoles.ProcessOut) && !Console.IsOutputRedirected && Consoles.Out.Profile.Capabilities.Ansi;

    private static UpdateCheckResult Check(SetupContext context)
    {
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("setup", Checking)))
        {
            return UpdateCheck.Check(handler: context.Http);
        }
    }

    private static int Run(SetupContext context, string? mutation, Func<int> body)
    {
        try
        {
            if (mutation is not null)
            {
                ReadOnlyGuard.EnsureSetupMutationAllowed(mutation, context.GetEnv);
            }

            return body();
        }
        catch (ConfirmationAbortedException exc)
        {
            return SyncCommon.ExitUserAbort(exc).Code;
        }
        catch (UpdateCheckException exc)
        {
            Panels.Error(exc.Message);
            return ExitCodes.Api;
        }
        catch (Exception exc) when (exc is SetupException or ReadOnlyException)
        {
            Panels.Error(exc.Message);
            return ExitCodes.User;
        }
    }
}
