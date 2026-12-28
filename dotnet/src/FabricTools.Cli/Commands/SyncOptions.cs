using System.CommandLine;
using System.Globalization;
using FabricTools.Cli.Help;

namespace FabricTools.Cli.Commands;

/// <summary>
/// Shared help strings and option factories for sync commands (mirrors <c>cli/options.py</c>). Keep short/long pairs
/// following FLAGS.md; kind-specific flags (<c>--cells</c>, <c>--publish</c>, …) stay in the command classes.
/// </summary>
internal static class SyncOptions
{
    private static readonly string WsArtifact = HelpProse.Metavar("workspace:artifact");
    private static readonly string WsStar = HelpProse.Metavar("workspace:*");
    private static readonly string WsGuid = HelpProse.Metavar("workspace GUID");

    /// <summary>Appended to every help string that takes a remote selector on the command line.</summary>
    private const string LinkNote = " Fabric / Power BI item URLs work too.";

    /// <summary>Help for an optional (or always-required) flag; <paramref name="when"/> adds a mode scope prefix.</summary>
    public static string OptionHelp(string body, string? when = null) =>
        when is null ? body.Trim() : $"({when}) {body.Trim()}";

    /// <summary>Help for a flag that is required unless <paramref name="without"/> is satisfied.</summary>
    public static string ConditionalRequiredHelp(string body, string without = "-m or -d") =>
        $"(required without {without}) {body.Trim()}";

    public static readonly string ManifestHelp = OptionHelp(
        "Deployment manifest stem or path (.ftdep). " +
        "Alone: load targets/origins (and local paths). With a successful run or dry-run: write/update the manifest.");

    public static readonly string ManifestDeleteHelp = OptionHelp(
        $"Load {WsArtifact} targets from a .ftdep (entries with itemId). Manifest is not rewritten after delete.");

    public static readonly string FilterHelp = OptionHelp(
        $"Case-insensitive displayName substring; only valid with {WsStar} on --origin or --target.");

    public static readonly string GuidRemapHelp = OptionHelp(
        "JSON file remapping source GUID → target GUID. Applied in memory to definition text before create/update " +
        "(skips .platform). Repeatable or comma-separated; one file may broadcast to all targets, or pair 1:1 with targets.",
        when: "deploy only");

    public static readonly string SilentHelp = OptionHelp("Skip confirmation prompts.");

    public static readonly string OriginDownloadHelp = ConditionalRequiredHelp(
        $"Remote {WsArtifact} to download. Repeatable or comma-separated (spaces after commas OK). One workspace only." + LinkNote);

    public static readonly string TargetDownloadHelp = OptionHelp(
        "Local destination path. Defaults to remote display name with the kind extension in the current folder. " +
        "A path ending in \\ (or . / ..) is a folder: the remote name is used inside it. " +
        "Repeatable or comma-separated (spaces after commas OK). One path may broadcast to all origins.");

    public static readonly string TargetDeployHelp = ConditionalRequiredHelp(
        $"Remote {WsGuid} (create) / {WsArtifact} (overwrite), or a local path when --origin is remote. " +
        "Local+remote: roles inferred from type. Repeatable or comma-separated (spaces after commas OK)." + LinkNote);

    public static readonly string OriginDeployHelp = ConditionalRequiredHelp(
        $"Local path or remote {WsArtifact} (either flag may hold the local path). " +
        "Local+remote: roles inferred from type; remote-to-remote is origin → target. " +
        "Repeatable or comma-separated (spaces after commas OK). One source may broadcast to all remotes." + LinkNote);

    public static readonly string NameDeployHelp = OptionHelp(
        "Display name. Defaults to file/folder stem or origin display name.", when: "create only");

    public static readonly string TargetCompareHelp = ConditionalRequiredHelp(
        $"Remote {WsArtifact}, or a local path when --origin is remote. Local+remote: roles inferred from type. " +
        "Must 1:1 match the other side (no broadcast). Repeatable or comma-separated (spaces after commas OK)." + LinkNote);

    public static readonly string OriginCompareHelp = ConditionalRequiredHelp(
        $"Local path or remote {WsArtifact} (either flag may hold the local path). " +
        "Local+remote: roles inferred from type; remote-to-remote is origin → target. " +
        "Must 1:1 match the other side (no broadcast)." + LinkNote);

    public static readonly string TargetDeleteHelp = ConditionalRequiredHelp(
        $"{WsArtifact} GUID. Repeatable or comma-separated (spaces after commas OK). " +
        $"Also accepts {WsStar} (all items of this kind)." + LinkNote);

    public static readonly string RoleTargetHelp = OptionHelp(
        $"{WsArtifact} or {WsStar}. Repeatable or comma-separated (spaces after commas OK)." + LinkNote);

    public static readonly string DryRunDownloadHelp = OptionHelp("Validate targets and/or files only; do not download.");

    public static readonly string DryRunDeployHelp = OptionHelp("Validate targets and/or sources only; do not deploy.");

    public static readonly string DryRunCompareHelp = OptionHelp("Validate targets and/or sources only; do not compare.");

    public static readonly string DryRunDeleteHelp = OptionHelp("Validate targets only; do not delete.");

    public static readonly string TargetJobHelp = ConditionalRequiredHelp(
        $"{WsArtifact} GUID. Repeatable or comma-separated (spaces after commas OK). " +
        $"Also accepts {WsStar} (all items of this kind)." + LinkNote,
        without: "-m");

    public static readonly string FilterJobHelp = OptionHelp(
        $"Case-insensitive displayName substring; only valid with {WsStar} on --target.");

    public static readonly string ManifestJobHelp = OptionHelp(
        $"Load {WsArtifact} targets from a .ftdep (entries with itemId). Manifest is not rewritten.");

    public static readonly string DryRunJobHelp = OptionHelp("Validate targets only; do not start jobs.");

    public static readonly string NoWaitHelp = OptionHelp("Return once the service accepts each job; do not wait for it to finish.");

    public static readonly string NotifyHelp = OptionHelp("Show a Windows notification when everything has finished.");

    public static readonly string ParameterJobHelp = OptionHelp(
        "Job parameter as name=value or name:type=value (type: string, int, float, bool; default string). " +
        "Repeatable; one parameter per flag; applies to every target.");

    public static readonly string JobWatchHelp = OptionHelp(
        "Watch only this run (id from history or --no-wait); needs exactly one target. Default: every run in progress.");

    public static readonly string LimitHistoryHelp = OptionHelp("Most recent runs to list per item.");

    /// <summary>Repeatable text option: one value per occurrence (<c>-t a -t b</c>), like Click <c>multiple=True</c>.</summary>
    public static Option<string[]> Multi(string name, string alias, string help) => new(name, alias)
    {
        Description = help,

        // One value per flag occurrence; a second bare token is an unexpected extra argument.
        AllowMultipleArgumentsPerToken = false,
    };

    /// <summary>Single text option (last occurrence wins, like Click).</summary>
    public static Option<string?> Single(string name, string? alias, string help) => new(name, alias is null ? [] : [alias])
    {
        Description = help,
        Arity = ArgumentArity.ExactlyOne,
    };

    /// <summary>Single text option that must be given (Typer <c>...</c>); marked <c>[required]</c> in help.</summary>
    public static Option<string?> RequiredText(string name, string? alias, string help) => new(name, alias is null ? [] : [alias])
    {
        Description = help,
        Arity = ArgumentArity.ExactlyOne,
        Required = true,
    };

    /// <summary>Boolean switch that takes no value.</summary>
    public static Option<bool> Flag(string name, string? alias, string help, bool defaultValue = false) => new(name, alias is null ? [] : [alias])
    {
        Description = help,
        Arity = ArgumentArity.Zero,
        DefaultValueFactory = _ => defaultValue,
    };

    public static Option<string[]> Origin(string help) => Multi("--origin", "-o", help);

    public static Option<string[]> Target(string help) => Multi("--target", "-t", help);

    public static Option<string?> Manifest(string? help = null) => Single("--manifest", "-m", help ?? ManifestHelp);

    public static Option<string?> Filter(string? help = null) => Single("--filter", "-f", help ?? FilterHelp);

    public static Option<bool> Silent() => Flag("--silent", "-s", SilentHelp);

    public static Option<bool> DryRun(string help) => Flag("--dry-run", "-d", help);

    /// <summary>Row limit per item; the runner rejects values below 1.</summary>
    public static Option<int> Limit(string help, int shown) => new Option<int>("--limit", "-l")
    {
        Description = help,
        Arity = ArgumentArity.ExactlyOne,
        DefaultValueFactory = _ => shown,
        CustomParser = result =>
        {
            if (int.TryParse(result.Tokens[0].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }

            result.AddError("--limit / -l must be a whole number.");
            return shown;
        },
    }.ShowDefault(shown.ToString(CultureInfo.InvariantCulture));

    public static Option<string[]> Name(string? help = null) => Multi("--name", "-n", help ?? NameDeployHelp);

    public static Option<string[]> Remap(string? help = null) => Multi("--remap", "-r", help ?? GuidRemapHelp);

    /// <summary>Values of a repeatable option, or null when absent (Typer's <c>None</c>).</summary>
    public static IReadOnlyList<string>? Values(ParseResult parse, Option<string[]> option) =>
        parse.GetValue(option) is { Length: > 0 } values ? values : null;
}
