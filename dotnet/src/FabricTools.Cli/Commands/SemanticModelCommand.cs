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
        var member = new Command("member", "Add or remove members on a semantic-model role.")
        {
            RoleAction("add", "Add a member to a role on semantic model(s) via XMLA.", XmlaRoleAction.MemberAdd, RoleOption(), MemberOption()),
            RoleAction("remove", "Remove a member from a role on semantic model(s) via XMLA.", XmlaRoleAction.MemberRemove, RoleOption(), MemberOption()),
        };
        CliApp.ShowHelpWhenBare(member);

        var filter = new Command("filter", "Set or clear a role's DAX row filter (RLS) on a table.")
        {
            RoleAction("set", "Set the DAX row filter on a table for a role via XMLA.", XmlaRoleAction.FilterSet, RoleOption(), TableOption(), ExpressionOption()),
            RoleAction("clear", "Clear the DAX row filter on a table for a role via XMLA (object-level security is kept).", XmlaRoleAction.FilterClear, RoleOption(), TableOption()),
        };
        CliApp.ShowHelpWhenBare(filter);

        var ols = new Command("ols", "Set or clear object-level security (OLS) on a table or column.")
        {
            RoleAction("set", "Hide (none) or show (read) a table or column for a role via XMLA.", XmlaRoleAction.OlsSet, RoleOption(), TableOption(), ColumnOption(), AccessOption()),
            RoleAction("clear", "Clear object-level security on a table or column for a role via XMLA.", XmlaRoleAction.OlsClear, RoleOption(), TableOption(), ColumnOption()),
        };
        CliApp.ShowHelpWhenBare(ols);

        var group = new Command("role", "Manage semantic-model roles: RLS filters, object-level security and members (XMLA).")
        {
            RoleAction("list", "List roles with permissions, filters, object-level security and members via XMLA.", XmlaRoleAction.List),
            RoleAction("create", "Create a role on semantic model(s) via XMLA.", XmlaRoleAction.RoleCreate, RoleOption(), DescriptionOption(), PermissionOption("Model permission for the new role; default Read.")),
            RoleAction("delete", "Delete a role, with its members and permissions, via XMLA.", XmlaRoleAction.RoleDelete, RoleOption()),
            RoleAction("rename", "Rename a role via XMLA.", XmlaRoleAction.RoleRename, RoleOption(), NewNameOption()),
            RoleAction("set", "Change a role's description and/or model permission via XMLA.", XmlaRoleAction.RoleSet, RoleOption(), DescriptionOption(), PermissionOption("New model permission.")),
            filter,
            ols,
            member,
            RoleFileAction(
                "export",
                "Write roles of semantic model(s) to *.roles.json file(s) via XMLA.",
                Sync.Kinds.RoleFileAction.Export,
                OptionHelp("Model(s) to read: workspace:artifact or workspace:*."),
                OptionHelp("Roles file path or stem (default: <model>.roles.json)."),
                "Resolve targets and paths only; do not call XMLA."),
            RoleFileAction(
                "compare",
                "Compare a roles file (or another model's roles) with semantic model roles via XMLA.",
                Sync.Kinds.RoleFileAction.Compare,
                OptionHelp("Source: a *.roles.json file, or workspace:artifact to compare with another model."),
                OptionHelp("Model(s) to compare: workspace:artifact or workspace:* (either flag may hold the file)."),
                "Resolve targets and read files only; do not call XMLA."),
            RoleFileAction(
                "apply",
                "Make semantic model roles match a roles file (or another model) via XMLA.",
                Sync.Kinds.RoleFileAction.Apply,
                OptionHelp("Source: a *.roles.json file, or workspace:artifact to copy another model's roles."),
                OptionHelp("Model(s) to change: workspace:artifact or workspace:*; one source may go to several models."),
                "Read the models and print the planned changes; do not change them."),
        };
        CliApp.ShowHelpWhenBare(group);
        return group;
    }

    /// <summary><c>role export|compare|apply</c>: from → to like the sync commands, plus prune / members scope.</summary>
    private static Command RoleFileAction(
        string name, string description, Sync.Kinds.RoleFileAction action, string originHelp, string targetHelp, string dryRunHelp)
    {
        var export = action == Sync.Kinds.RoleFileAction.Export;
        var origin = Origin(originHelp);
        var target = Target(targetHelp);
        var filter = Filter();
        var includeMembers = Flag("--include-members", "-i", OptionHelp(export
            ? "Write role members too (they usually differ per environment)."
            : "Also add / remove members, for roles whose source lists them."));
        var prune = Flag("--prune", null, OptionHelp(action == Sync.Kinds.RoleFileAction.Apply
            ? "Delete roles that are on the model but not in the source."
            : "Also show roles that are on the model but not in the source."));
        var silent = Silent();
        var dryRun = DryRun(OptionHelp(dryRunHelp));
        var manifest = Manifest(OptionHelp(
            "semantic-model-role .ftdep stem or path: alone it loads the entries; with -o / -t it saves them after success."));
        var command = new Command(name, description) { origin, target, manifest };
        if (!export)
        {
            command.Options.Add(prune);
        }

        command.Options.Add(includeMembers);
        command.Options.Add(filter);
        if (action != Sync.Kinds.RoleFileAction.Compare)
        {
            command.Options.Add(silent);
        }

        command.Options.Add(dryRun);
        command.SetAction(parse => SemanticModelRoleFileSync.RunRoleFileCommand(
            new SemanticModelRoleFileRequest
            {
                Action = action,
                OriginValues = Values(parse, origin),
                TargetValues = Values(parse, target),
                NameFilter = parse.GetValue(filter),
                Prune = !export && parse.GetValue(prune),
                IncludeMembers = parse.GetValue(includeMembers),
                Silent = action == Sync.Kinds.RoleFileAction.Compare || parse.GetValue(silent),
                DryRun = parse.GetValue(dryRun),
                Manifest = parse.GetValue(manifest),
                GetEnv = GetEnv,
            },
            MakeRoleClient?.Invoke() ?? new TomRoleClient(),
            MakeClient));
        return command;
    }

    private static Option<string?> RoleOption() => RequiredText("--role", "-r", "Model role name.");

    private static Option<string?> MemberOption() => RequiredText("--member", null, "Member UPN or Entra group display name (AzureAD).");

    private static Option<string?> TableOption() => RequiredText("--table", null, "Model table name.");

    private static Option<string?> ExpressionOption() => RequiredText("--expression", null, "DAX filter expression, e.g. [Country] = \"UK\".");

    private static Option<string?> ColumnOption() => Single("--column", null, OptionHelp("Column on --table; default: the table itself."));

    private static Option<string?> AccessOption() => RequiredText("--access", null, "none (hide) or read (show).");

    private static Option<string?> DescriptionOption() => Single("--description", null, OptionHelp("Role description; \"\" clears it."));

    private static Option<string?> PermissionOption(string help) =>
        Single("--permission", null, OptionHelp(help + " One of None, Read, ReadRefresh, Refresh, Administrator."));

    private static Option<string?> NewNameOption() => RequiredText("--name", "-n", "New role name.");

    /// <summary>
    /// One role subcommand: target, filter, silent and dry-run, plus <paramref name="extra"/> options. The request reads each extra
    /// option by its name, so one factory call per command is enough.
    /// </summary>
    private static Command RoleAction(string name, string description, XmlaRoleAction action, params Option<string?>[] extra)
    {
        var listing = action == XmlaRoleAction.List;
        var target = Target(RoleTargetHelp);
        target.Required = true;
        var filter = Filter();
        var silent = Flag("--silent", "-s", listing ? OptionHelp("Accepted for scripts; listing never prompts.") : SilentHelp);
        var dryRun = DryRun(OptionHelp(listing
            ? "Resolve targets only; do not call XMLA."
            : "Resolve targets and confirm plan only; do not change the model."));
        var command = new Command(name, description) { target };
        foreach (var option in extra)
        {
            command.Options.Add(option);
        }

        command.Options.Add(filter);
        command.Options.Add(silent);
        command.Options.Add(dryRun);
        command.SetAction(parse =>
        {
            string? Text(string flag) => extra.FirstOrDefault(o => o.Name == flag) is { } option ? parse.GetValue(option) : null;
            return SemanticModelRoleSync.RunSemanticModelRoleCommand(
                new SemanticModelRoleRequest
                {
                    Action = action,
                    TargetValues = Values(parse, target),
                    NameFilter = parse.GetValue(filter),
                    RoleName = Text("--role"),
                    MemberName = Text("--member"),
                    NewName = Text("--name"),
                    Description = Text("--description"),
                    Permission = Text("--permission"),
                    Table = Text("--table"),
                    Column = Text("--column"),
                    Expression = Text("--expression"),
                    Access = Text("--access"),
                    Silent = parse.GetValue(silent),
                    DryRun = parse.GetValue(dryRun),
                    GetEnv = GetEnv,
                },
                MakeRoleClient?.Invoke() ?? new TomRoleClient(),
                MakeClient);
        });
        return command;
    }

    private static int Run(SyncRequest request, bool excludeReport = false) =>
        SemanticModelSync.RunSemanticModelCommand(request, excludeReport, MakeClient, MakePowerBi);
}
