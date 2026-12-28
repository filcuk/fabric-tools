using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Tom;
using FabricTools.Xmla;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>semantic-model</c> group (mirrors <c>cli/commands/semantic_model.py</c>).</summary>
internal static class SemanticModelCommand
{
    /// <summary>Test hooks: client factory and environment lookup used by every semantic-model subcommand.</summary>
    internal static Func<FabricClient>? MakeClient { get; set; }

    internal static Func<PowerBiClient>? MakePowerBi { get; set; }

    internal static Func<string, string?>? GetEnv { get; set; }

    internal static Func<IXmlaRoleClient>? MakeRoleClient { get; set; }

    public static Command Build()
    {
        var model = new Command("semantic-model", "Fabric semantic model items.").InPanel(HelpRenderer.FabricPanel);
        model.Subcommands.Add(Download());
        model.Subcommands.Add(Deploy());
        model.Subcommands.Add(Compare());
        model.Subcommands.Add(Delete());
        model.Subcommands.Add(ItemJobCommand.Build(
            ItemJobSpecs.SemanticModelRefresh, "Refresh semantic model(s) via Power BI; waits unless --no-wait.", () => MakeClient, () => GetEnv, () => MakePowerBi));
        model.Subcommands.Add(ItemJobCommand.BuildStatus(ItemJobSpecs.SemanticModelRefresh, () => MakeClient, () => MakePowerBi));
        model.Subcommands.Add(ItemJobCommand.BuildHistory(ItemJobSpecs.SemanticModelRefresh, () => MakeClient, () => MakePowerBi));
        model.Subcommands.Add(ItemJobCommand.BuildWatch(ItemJobSpecs.SemanticModelRefresh, () => MakeClient, () => MakePowerBi));
        model.Subcommands.Add(Role());
        CliApp.ShowHelpWhenBare(model);
        return model;
    }

    private static Command Download()
    {
        var origin = Origin(OriginDownloadHelp);
        var target = Target(TargetDownloadHelp);
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDownloadHelp);
        var command = new Command("download", "Download semantic model definition(s) from Fabric to local folders.")
        {
            origin, target, manifest, filter, silent, dryRun,
        };
        command.SetAction(parse => Run(new SyncRequest
        {
            GetEnv = GetEnv,
            Mode = CommandMode.Download,
            TargetValues = Values(parse, target),
            OriginValues = Values(parse, origin),
            Silent = parse.GetValue(silent),
            DryRun = parse.GetValue(dryRun),
            NameFilter = parse.GetValue(filter),
            Manifest = parse.GetValue(manifest),
        }));
        return command;
    }

    private static Command Deploy()
    {
        var target = Target(TargetDeployHelp);
        var origin = Origin(OriginDeployHelp);
        var name = Name();
        var manifest = Manifest();
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDeployHelp);
        var excludeReport = Flag(
            "--exclude-report",
            "-e",
            OptionHelp("Model-only when the source also packages a report (reserved for thick .pbix skipReport; no-op for folders today)."));
        var command = new Command("deploy", "Deploy semantic model definition(s) (create or overwrite).")
        {
            target, origin, name, manifest, filter, silent, dryRun, excludeReport,
        };
        command.SetAction(parse => Run(
            new SyncRequest
            {
                GetEnv = GetEnv,
                Mode = CommandMode.Deploy,
                TargetValues = Values(parse, target),
                OriginValues = Values(parse, origin),
                Silent = parse.GetValue(silent),
                DryRun = parse.GetValue(dryRun),
                NameFilter = parse.GetValue(filter),
                Names = Values(parse, name),
                Manifest = parse.GetValue(manifest),
            },
            parse.GetValue(excludeReport)));
        return command;
    }

    private static Command Compare()
    {
        var target = Target(TargetCompareHelp);
        var origin = Origin(OriginCompareHelp);
        var manifest = Manifest();
        var filter = Filter();
        var dryRun = DryRun(DryRunCompareHelp);

        var command = new Command("compare", "Compare local/remote semantic model definitions to remote targets.")
        {
            target, origin, manifest, filter, dryRun,
        };
        command.SetAction(parse => Run(
            new SyncRequest
            {
                GetEnv = GetEnv,
                Mode = CommandMode.Compare,
                TargetValues = Values(parse, target),
                OriginValues = Values(parse, origin),
                Silent = true,
                DryRun = parse.GetValue(dryRun),
                NameFilter = parse.GetValue(filter),
                Manifest = parse.GetValue(manifest),
            }));
        return command;
    }

    private static Command Delete()
    {
        var target = Target(TargetDeleteHelp);
        var manifest = Manifest(ManifestDeleteHelp);
        var filter = Filter();
        var silent = Silent();
        var dryRun = DryRun(DryRunDeleteHelp);
        var command = new Command("delete", "Soft-delete semantic model(s); service cascades dependent reports.")
        {
            target, manifest, filter, silent, dryRun,
        };
        command.SetAction(parse => Run(new SyncRequest
        {
            GetEnv = GetEnv,
            Mode = CommandMode.Delete,
            TargetValues = Values(parse, target),
            Silent = parse.GetValue(silent),
            DryRun = parse.GetValue(dryRun),
            NameFilter = parse.GetValue(filter),
            Manifest = parse.GetValue(manifest),
        }));
        return command;
    }

    private static Command Role()
    {
        var member = new Command("member", "Add or remove members on a semantic-model RLS role.")
        {
            RoleAction("add", "Add a member to an RLS role on semantic model(s) via XMLA.", XmlaRoleAction.MemberAdd),
            RoleAction("remove", "Remove a member from an RLS role on semantic model(s) via XMLA.", XmlaRoleAction.MemberRemove),
        };
        CliApp.ShowHelpWhenBare(member);
        var role = new Command("role", "Manage semantic-model RLS role membership (XMLA).")
        {
            RoleAction("list", "List RLS roles and members for semantic model(s) via XMLA.", XmlaRoleAction.List),
            member,
        };
        CliApp.ShowHelpWhenBare(role);
        return role;
    }

    private static Command RoleAction(string name, string description, XmlaRoleAction action)
    {
        var listing = action == XmlaRoleAction.List;
        var target = Target(RoleTargetHelp);
        target.Required = true;
        var role = RequiredText("--role", "-r", "Model role name.");
        var member = RequiredText("--member", null, "Member UPN or Entra group display name (AzureAD).");
        var filter = Filter();
        var silent = Flag("--silent", "-s", listing ? OptionHelp("Accepted for scripts; listing never prompts.") : SilentHelp);
        var dryRun = DryRun(OptionHelp(listing
            ? "Resolve targets only; do not call XMLA."
            : "Resolve targets and confirm plan only; do not mutate."));
        var command = new Command(name, description) { target };
        if (!listing)
        {
            command.Options.Add(role);
            command.Options.Add(member);
        }

        command.Options.Add(filter);
        command.Options.Add(silent);
        command.Options.Add(dryRun);
        command.SetAction(parse => SemanticModelRoleSync.RunSemanticModelRoleCommand(
            new SemanticModelRoleRequest
            {
                Action = action,
                TargetValues = Values(parse, target),
                NameFilter = parse.GetValue(filter),
                RoleName = listing ? null : parse.GetValue(role),
                MemberName = listing ? null : parse.GetValue(member),
                Silent = parse.GetValue(silent),
                DryRun = parse.GetValue(dryRun),
                GetEnv = GetEnv,
            },
            MakeRoleClient?.Invoke() ?? new TomRoleClient(),
            MakeClient));
        return command;
    }

    private static int Run(SyncRequest request, bool excludeReport = false) =>
        SemanticModelSync.RunSemanticModelCommand(request, excludeReport, MakeClient, MakePowerBi);
}
