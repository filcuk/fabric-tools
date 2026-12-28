using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Sync;
using FabricTools.Tom;
using FabricTools.Xmla;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>pack</c> group (mirrors <c>cli/commands/pack.py</c>).</summary>
internal static class PackCommand
{
    /// <summary>Test hooks: client factories and environment lookup.</summary>
    internal static Func<FabricClient>? MakeClient { get; set; }

    internal static Func<PowerBiClient>? MakePowerBi { get; set; }

    internal static Func<string, string?>? GetEnv { get; set; }

    /// <summary>Test hook: XMLA client for <c>semantic-model-role</c> entries (default: TOM).</summary>
    internal static Func<IXmlaRoleClient>? MakeRoleClient { get; set; }

    public static Command Build()
    {
        var pack = new Command("pack", "Multi-kind deployment packs (.ftdep schema v3).")
        {
            Action(CommandMode.Download, "Download all items in a multi-kind pack (ordered by kind)."),
            Action(CommandMode.Deploy, "Deploy all items in a multi-kind pack (ordered by kind)."),
            Action(CommandMode.Compare, "Compare all items in a multi-kind pack (ordered by kind)."),
            Action(CommandMode.Delete, "Delete all items in a multi-kind pack (reverse kind order)."),
        }.InPanel(HelpRenderer.LocalPanel);
        CliApp.ShowHelpWhenBare(pack);
        return pack;
    }

    private static Command Action(CommandMode mode, string description)
    {
        var manifest = RequiredText("--manifest", "-m", OptionHelp("Pack manifest stem or path (.ftdep schema v3)."));
        var silent = Silent();
        var dryRun = DryRun(OptionHelp($"Validate only; do not {mode.ToWord()}."));
        var remap = Remap(GuidRemapHelp + " Overrides pack/entry remap path refs for this run.");
        var publish = Flag("--publish", "-p", OptionHelp("After dataflow create/update, run Apply Changes."));
        var schedules = Flag("--include-schedules", "-i", OptionHelp("Include pipeline .schedules when present in the pack."));
        var excludeModel = Flag("--exclude-model", "-e", OptionHelp("Report-only (do not join semantic model)."));

        var command = new Command(mode.ToWord(), description) { manifest };
        if (mode != CommandMode.Compare)
        {
            command.Options.Add(silent);
        }

        command.Options.Add(dryRun);
        if (mode == CommandMode.Deploy)
        {
            command.Options.Add(remap);
            command.Options.Add(publish);
        }

        if (mode != CommandMode.Delete)
        {
            command.Options.Add(schedules);
            command.Options.Add(excludeModel);
        }

        bool Given(ParseResult parse, Option<bool> option) => command.Options.Contains(option) && parse.GetValue(option);
        command.SetAction(parse => PackRunner.RunPackCommand(
            new PackRequest
            {
                Mode = mode,
                Manifest = parse.GetValue(manifest)!,
                Silent = mode == CommandMode.Compare || Given(parse, silent),
                DryRun = parse.GetValue(dryRun),
                RemapValues = mode == CommandMode.Deploy ? Values(parse, remap) : null,
                Publish = Given(parse, publish),
                IncludeSchedules = Given(parse, schedules),
                ExcludeModel = Given(parse, excludeModel),
                GetEnv = GetEnv,
            },
            MakeClient,
            MakePowerBi,
            MakeRoleClient ?? (() => new TomRoleClient())));
        return command;
    }
}
