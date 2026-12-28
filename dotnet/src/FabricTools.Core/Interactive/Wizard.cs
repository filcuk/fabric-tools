using FabricTools.Definitions;
using FabricTools.Display;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;
using FabricTools.Xmla;

namespace FabricTools.Interactive;

/// <summary>
/// Guided prompts that build one request and hand it to the same runners as the commands (mirrors <c>interactive.py</c>).
/// </summary>
public sealed class Wizard(
    IWizardPrompts prompts,
    Func<string, SyncRequest, KindOptions, int> runKind,
    Func<SemanticModelRoleRequest, int> runRole,
    Func<SemanticModelRoleFileRequest, int> runRoleFile)
{
    internal const string BackValue = "__back__";

    private const string Roles = "roles";
    private const string RoleList = "role_list";
    private const string RoleCreate = "role_create";
    private const string RoleSet = "role_set";
    private const string RoleRename = "role_rename";
    private const string FilterSet = "filter_set";
    private const string FilterClear = "filter_clear";
    private const string OlsSet = "ols_set";
    private const string OlsClear = "ols_clear";
    private const string MemberAdd = "member_add";
    private const string MemberRemove = "member_remove";
    private const string RoleExport = "role_export";
    private const string RoleCompare = "role_compare";
    private const string RoleApply = "role_apply";
    private const string Execute = "execute";
    private const string DryBoth = "dry_both";
    private const string DryTargets = "dry_targets";
    private const string DryFiles = "dry_files";
    private const string Shortcuts = "1234567890acdefghi";

    /// <summary>The <c>semantic-model role</c> commands, in the order the wizard offers them.</summary>
    private static readonly (string Value, string Label, XmlaRoleAction? Xmla, RoleFileAction? File)[] RoleActions =
    [
        (RoleList, "list roles", XmlaRoleAction.List, null),
        (RoleCreate, "create role", XmlaRoleAction.RoleCreate, null),
        ("role_delete", "delete role", XmlaRoleAction.RoleDelete, null),
        (RoleRename, "rename role", XmlaRoleAction.RoleRename, null),
        (RoleSet, "set role description / permission", XmlaRoleAction.RoleSet, null),
        (FilterSet, "set table filter (RLS)", XmlaRoleAction.FilterSet, null),
        (FilterClear, "clear table filter", XmlaRoleAction.FilterClear, null),
        (OlsSet, "set object-level security (OLS)", XmlaRoleAction.OlsSet, null),
        (OlsClear, "clear object-level security", XmlaRoleAction.OlsClear, null),
        (MemberAdd, "add member", XmlaRoleAction.MemberAdd, null),
        (MemberRemove, "remove member", XmlaRoleAction.MemberRemove, null),
        (RoleExport, "export roles to a file", null, RoleFileAction.Export),
        (RoleCompare, "compare roles with a file or model", null, RoleFileAction.Compare),
        (RoleApply, "apply roles from a file or model", null, RoleFileAction.Apply),
    ];

    private static readonly string[] Permissions = [.. Enum.GetNames<ModelAccess>()];

    private static readonly string[] Tools =
    [
        ManifestKinds.Notebook, ManifestKinds.Dataflow, ManifestKinds.DataflowGen1, ManifestKinds.Environment, ManifestKinds.OrgApp,
        ManifestKinds.VariableLibrary, ManifestKinds.Pipeline, ManifestKinds.Udf, ManifestKinds.SemanticModel, ManifestKinds.Report,
        ManifestKinds.PaginatedReport,
    ];

    private string _tool = string.Empty;
    private string _activity = string.Empty;
    private string _runMode = string.Empty;
    private bool _fromRemote;
    private List<string> _targets = [];
    private List<string> _files = [];
    private List<string> _origins = [];
    private List<string?> _names = [];
    private bool _silent;
    private KindOptions _options = new();
    private List<string>? _remaps;
    private string _roleAction = string.Empty;
    private string? _roleName;
    private string? _memberName;
    private string? _newName;
    private string? _description;
    private string? _permission;
    private string? _table;
    private string? _column;
    private string? _expression;
    private string? _access;
    private bool _prune;
    private bool _includeMembers;
    private string? _manifest;

    private bool IsRole => _activity == Roles;

    private bool IsRoleFile => IsRole && RoleAction.File is not null;

    private (string Value, string Label, XmlaRoleAction? Xmla, RoleFileAction? File) RoleAction =>
        RoleActions.Single(a => a.Value == _roleAction);

    private bool IsDryRun => _runMode != Execute;

    private bool IsDelete => _activity == "delete";

    private bool IsCompare => _activity == "compare";

    private bool IsDeploy => _activity == "deploy";

    /// <summary>Only a deploy or compare that reads both sides can take its content from a file or from another item.</summary>
    private bool AsksForSource => IsRole
        ? _roleAction is RoleCompare or RoleApply
        : (IsDeploy || IsCompare) && _runMode is Execute or DryBoth;

    /// <summary>Role compare, like every compare, has no confirmation to skip.</summary>
    private bool IsAnyCompare => IsCompare || (IsRole && _roleAction == RoleCompare);

    private bool AsksSilent => !IsDryRun && !IsAnyCompare;

    /// <summary>Ask, run and return the exit code.</summary>
    public int Run()
    {
        try
        {
            Banner.Print(Banner.Subtitle);
            Echo.Line(string.Empty);
            Echo.Line("Use arrow keys or 1-9 + Enter to select. Esc or ← Back goes to the previous step. Ctrl+C cancels.\n");
            Ask();
            return !IsRole ? runKind(_tool, SyncRequestFromAnswers(), _options)
                : IsRoleFile ? runRoleFile(RoleFileRequest())
                : runRole(RoleRequest());
        }
        catch (SyncExitException exit)
        {
            return exit.Code;
        }
    }

    private void Ask()
    {
        (Action Ask, Func<bool> Applies)[] steps =
        [
            (AskTool, () => true),
            (AskActivity, () => true),
            (AskRoleAction, () => IsRole),
            (AskRunMode, () => true),
            (AskSource, () => AsksForSource),
            (AskInputs, () => true),
            (AskOptions, () => true),
            (AskProceed, () => true),
        ];
        var index = 0;
        while (index < steps.Length)
        {
            try
            {
                if (steps[index].Applies())
                {
                    steps[index].Ask();
                }

                index++;
            }
            catch (WizardBackException)
            {
                do
                {
                    index--;
                }
                while (index >= 0 && !steps[index].Applies());

                if (index < 0)
                {
                    throw SyncCommon.ExitUserAbort();
                }
            }
        }
    }

    private void AskTool() => _tool = Select("Select tool", [.. Tools.Select(t => (t, t))], ManifestKinds.Notebook);

    private void AskActivity()
    {
        List<(string, string)> choices = [("download", "download"), ("deploy", "deploy"), ("compare", "compare"), ("delete", "delete")];
        if (_tool == ManifestKinds.SemanticModel)
        {
            choices.Add(("roles (RLS / OLS)", Roles));
        }

        _activity = Select("Select activity", choices, "download");
    }

    private void AskRoleAction() =>
        _roleAction = Select("Select role action", [.. RoleActions.Select(a => (a.Label, a.Value))], RoleList);

    private void AskRunMode()
    {
        var execute = IsRole ? RoleAction.Label : _activity;
        List<(string, string)> choices = [($"Execute ({execute})", Execute)];
        if (!IsRole && !IsDelete)
        {
            choices.Add(("Dry-run: validate targets and sources", DryBoth));
        }

        choices.Add((IsRole ? "Dry-run: show what would happen" : "Dry-run: validate remote targets only", DryTargets));
        if (!IsRole && !IsDelete)
        {
            choices.Add(("Dry-run: validate local files only", DryFiles));
        }

        _runMode = Select("How should this run?", choices, Execute);
    }

    private void AskSource()
    {
        var service = _tool is ManifestKinds.DataflowGen1 or ManifestKinds.PaginatedReport ? "Power BI" : "Fabric";
        _fromRemote = Select(
            "Select source",
            IsRole
                ? [("Local roles file (.roles.json)", "file"), ("Another semantic model (workspace:artifact)", "origin")]
                : [("Local file / folder", "file"), ($"{service} origin (workspace:artifact)", "origin")],
            "file") == "origin";
    }

    private void AskInputs()
    {
        (_targets, _files, _origins, _names) = ([], [], [], []);
        if (_runMode == DryFiles)
        {
            Repeat("Add another file?", () => _files.Add(Text(FilePrompt())));
        }
        else if (AsksForSource)
        {
            AskPairs();
        }
        else if (_roleAction == RoleExport)
        {
            Repeat("Add another semantic model?", () => _origins.Add(Text("Enter semantic model workspace:artifact or item URL")));
            var file = Text($"Roles file path (leave blank for <model name>{SemanticModelRoleFileSync.Suffix})", allowEmpty: true);
            if (file.Length > 0)
            {
                _files.Add(file);
            }
        }
        else
        {
            if (_activity == "download")
            {
                Echo.Line("\nEnter target(s). Local path defaults to remote name + extension.");
                Echo.Line("A local path ending in \\ is a folder: the remote name is used inside it.");
            }

            Repeat("Add another target?", () => _targets.Add(Text(TargetPrompt())));
            if (_activity == "download" && _runMode != DryTargets && Confirm("Specify local destination path(s)?"))
            {
                _files.AddRange([.. _targets.Select(target => Text($"{FilePrompt()} for {target}"))]);
            }
        }
    }

    private void AskPairs()
    {
        var source = _fromRemote ? "origin" : "file";
        Echo.Line($"\nEnter {source}/target pairs.");
        Repeat($"Add another {source}/target pair?", () =>
        {
            (_fromRemote ? _origins : _files).Add(Text(_fromRemote ? "Enter origin workspace:artifact or item URL" : FilePrompt()));
            var target = Text(TargetPrompt());
            _targets.Add(target);
            var creates = IsDeploy && IsCreateTarget(target);
            var name = creates
                ? Text($"Display name for create (leave blank to {(_fromRemote ? "use origin name" : "derive from file")})", allowEmpty: true)
                : string.Empty;

            // One entry per target, so names cannot slip to another item.
            _names.Add(name.Length > 0 ? name : null);
        });
    }

    private void AskOptions()
    {
        (_silent, _options, _remaps) = (false, new KindOptions(), null);
        (_roleName, _memberName, _newName, _description, _permission, _table, _column, _expression, _access) =
            (null, null, null, null, null, null, null, null, null);
        (_prune, _includeMembers, _manifest) = (false, false, null);
        if (IsRole)
        {
            AskRoleOptions();
        }

        if (AsksSilent)
        {
            _silent = Confirm("Silent mode (skip confirmation prompts)?");
        }

        if (IsRoleFile)
        {
            AskRoleManifest();
        }
        else if (!IsRole)
        {
            AskKindOptions();
        }

        PrintSummary();
    }

    private void AskRoleOptions()
    {
        switch (_roleAction)
        {
            case RoleList:
                return;
            case RoleExport:
                _includeMembers = Confirm("Include role members in the file?");
                return;
            case RoleCompare or RoleApply:
                _prune = Confirm(_roleAction == RoleApply
                    ? "Delete roles that are not in the source (prune)?"
                    : "Show roles that are not in the source as deleted (prune)?");
                _includeMembers = Confirm("Include role members?");
                return;
        }

        _roleName = Text("Role name");
        switch (_roleAction)
        {
            case RoleCreate:
                _description = Optional(Text("Description (leave blank for none)", allowEmpty: true));
                _permission = Select("Model permission", [.. Permissions.Select(p => (p, p))], nameof(ModelAccess.Read));
                break;
            case RoleRename:
                _newName = Text("New role name");
                break;
            case RoleSet:
                AskRoleSet();
                break;
            case FilterSet:
                _table = Text("Table name");
                _expression = Text("DAX filter expression (e.g. [Country] = \"UK\")");
                break;
            case FilterClear:
                _table = Text("Table name");
                break;
            case OlsSet or OlsClear:
                _table = Text("Table name");
                _column = Optional(Text("Column name (leave blank for the whole table)", allowEmpty: true));
                if (_roleAction == OlsSet)
                {
                    _access = Select("Access", [("none (hidden)", "none"), ("read", "read")], "none");
                }

                break;
            case MemberAdd or MemberRemove:
                _memberName = Text("Member UPN or Entra group display name");
                break;
        }
    }

    private void AskRoleSet()
    {
        const string unchanged = "__unchanged__";
        while (true)
        {
            _description = Optional(Text("New description (leave blank to keep)", allowEmpty: true));
            var permission = Select("Model permission", [("(keep)", unchanged), .. Permissions.Select(p => (p, p))], unchanged);
            _permission = permission == unchanged ? null : permission;
            if (_description is not null || _permission is not null)
            {
                return;
            }

            Echo.Line("Change the description, the permission or both.");
        }
    }

    private void AskRoleManifest()
    {
        if (!Confirm("Save to a deployment manifest (.ftdep) after the run?"))
        {
            return;
        }

        var stem = Text("Manifest name or path (e.g. test → test.ftdep)");
        if (!File.Exists(Manifest.ResolvePath(stem)) || Confirm("That manifest already exists. Replace it?"))
        {
            _manifest = stem;
        }
    }

    private static string? Optional(string value) => value.Length > 0 ? value : null;

    private void AskKindOptions()
    {
        if (_tool == ManifestKinds.Notebook && IsCompare && !IsDryRun)
        {
            _options = _options with { IgnoreOutputs = Confirm("Ignore notebook cell outputs in .ipynb diffs?") };
        }

        if (_tool == ManifestKinds.Report && !IsDelete)
        {
            _options = _options with { ExcludeModel = Confirm("Exclude semantic model (report only)?") };
        }

        if (_tool == ManifestKinds.Pipeline && !IsDelete)
        {
            _options = _options with
            {
                IncludeSchedules = Confirm(
                    "Include schedules (.schedules)? Default is pipeline-only (overwrite preserves remote schedules)."),
            };
        }

        if (_tool == ManifestKinds.Dataflow && IsDeploy)
        {
            _options = _options with { Publish = Confirm("Publish after deploy (Fabric Apply Changes / prepare for refresh)?") };
        }

        if (IsDeploy && ManifestKinds.RemapKinds.Contains(_tool) && Confirm("Apply GUID remap file(s)?"))
        {
            Prose.EchoHint("  Same as --remap / -r on deploy.");
            List<string> paths = [];
            Repeat("Add another remap file?", () => paths.Add(Text("GUID remap JSON path")));
            _remaps = paths;
        }
    }

    private void PrintSummary()
    {
        static string YesNo(bool value) => value ? "yes" : "no";
        (string Key, string? Value)[] rows =
        [
            ("tool", _tool),
            ("activity", IsRole ? $"roles: {RoleAction.Label}" : _activity),
            ("dry-run", YesNo(IsDryRun)),
            ("silent", IsAnyCompare ? null : YesNo(_silent)),
            ("targets", string.Join(", ", _targets)),
            ("files", string.Join(", ", _files)),
            ("origins", string.Join(", ", _origins)),
            ("names", _names.Any(n => n is not null) ? string.Join(", ", _names.Select(n => n ?? "(from source)")) : null),
            ("role", _roleName),
            ("new name", _newName),
            ("description", _description),
            ("permission", _permission),
            ("table", _table),
            ("column", _column),
            ("expression", _expression),
            ("access", _access),
            ("member", _memberName),
            ("prune", _roleAction is RoleCompare or RoleApply ? YesNo(_prune) : null),
            ("include-members", IsRoleFile ? YesNo(_includeMembers) : null),
            ("manifest", _manifest),
            ("ignore-outputs", _options.IgnoreOutputs ? "yes" : null),
            ("exclude-model", _tool == ManifestKinds.Report && !IsDelete ? YesNo(_options.ExcludeModel) : null),
            ("include-schedules", _tool == ManifestKinds.Pipeline && !IsDelete ? YesNo(_options.IncludeSchedules) : null),
            ("publish", _tool == ManifestKinds.Dataflow && IsDeploy ? YesNo(_options.Publish) : null),
            ("remap", _remaps is null ? null : string.Join(", ", _remaps)),
        ];
        var shown = rows.Where(r => !string.IsNullOrEmpty(r.Value)).ToList();
        var width = shown.Max(r => r.Key.Length) + 1;
        Echo.Line("\nSummary:");
        foreach (var (key, value) in shown)
        {
            Echo.Line($"  {(key + ":").PadRight(width)} {value}");
        }
    }

    private void AskProceed()
    {
        if (!Confirm("Proceed?", defaultValue: true))
        {
            throw SyncCommon.ExitUserAbort();
        }
    }

    private SemanticModelRoleRequest RoleRequest() => new()
    {
        Action = RoleAction.Xmla!.Value,
        TargetValues = _targets,
        RoleName = _roleName,
        MemberName = _memberName,
        NewName = _newName,
        Description = _description,
        Permission = _permission,
        Table = _table,
        Column = _column,
        Expression = _expression,
        Access = _access,
        Silent = _silent,
        DryRun = IsDryRun,
    };

    /// <summary>Export reads the models (<c>-o</c>) into a file (<c>-t</c>); compare and apply read the source (<c>-o</c>) into models.</summary>
    private SemanticModelRoleFileRequest RoleFileRequest()
    {
        var export = _roleAction == RoleExport;
        return new SemanticModelRoleFileRequest
        {
            Action = RoleAction.File!.Value,
            OriginValues = export ? _origins : NullIfEmpty(_files.Count > 0 ? _files : _origins),
            TargetValues = NullIfEmpty(export ? _files : _targets),
            Prune = _prune,
            IncludeMembers = _includeMembers,
            Silent = _silent,
            DryRun = IsDryRun,
            Manifest = _manifest,
        };
    }

    private SyncRequest SyncRequestFromAnswers()
    {
        // Same layout as the commands: download reads from --origin, everything else writes to (or reads) --target.
        var download = _activity == "download";
        var sources = _files.Count > 0 ? _files : _origins;
        var complete = _targets.Count > 0 && (sources.Count > 0 || (download && _runMode != DryTargets));
        return new SyncRequest
        {
            Mode = _activity switch
            {
                "download" => CommandMode.Download,
                "deploy" => CommandMode.Deploy,
                "compare" => CommandMode.Compare,
                _ => CommandMode.Delete,
            },
            TargetValues = NullIfEmpty(download ? _files : _targets),
            OriginValues = NullIfEmpty(download ? _targets : sources),
            Silent = _silent,
            DryRun = IsDryRun,
            Names = _names.Any(n => n is not null) ? _names : null,
            RemapValues = _remaps,
            OnSuccess = complete && !IsDelete ? OfferManifest : null,
        };
    }

    private static List<string>? NullIfEmpty(List<string> values) => values.Count > 0 ? values : null;

    /// <summary>After a successful run or dry-run, optionally save it as a <c>.ftdep</c>.</summary>
    internal void OfferManifest(SyncSuccess success)
    {
        if (success.Items.Count == 0 || !Confirm("Save deployment manifest?", allowBack: false))
        {
            return;
        }

        var stem = Text("Manifest name or path (e.g. test → test.ftdep)", allowBack: false);
        if (File.Exists(Manifest.ResolvePath(stem)) && !Confirm("That manifest already exists. Replace it?", allowBack: false))
        {
            return;
        }

        string? remap = null;
        if (ManifestKinds.RemapKinds.Contains(_tool) && Confirm("Store a pack-level GUID remap path in the manifest?", allowBack: false))
        {
            remap = Text("GUID remap JSON path (stored relative to the .ftdep)", allowBack: false);
        }

        var results = success.OpResults;
        var modelIds = results is not null && _tool == ManifestKinds.Report ? Manifest.SemanticModelIdOverridesFromResults(results) : null;
        try
        {
            var built = Manifest.FromWorkItems(
                success.Items,
                _tool,
                success.DisplayNames,
                results is null ? null : Manifest.ItemIdOverridesFromResults(results),
                modelIds?.Any(id => id is not null) == true ? modelIds : null,
                remap);
            var (path, written) = Manifest.Save(stem, built);
            if (written)
            {
                Echo.Line($"Wrote manifest: {DisplayFormat.FormatLocalPath(path)}", Palette.Ok);
            }
        }
        catch (ManifestException exc)
        {
            Panels.Warn($"manifest not written: {exc.Message}");
        }
    }

    private string TargetPrompt() => _activity switch
    {
        Roles => "Enter semantic model workspace:artifact or item URL",
        "deploy" when _tool == ManifestKinds.DataflowGen1 => "Enter target workspace GUID (create only)",
        "deploy" => "Enter target workspace GUID (create) or workspace:artifact / item URL (overwrite)",
        _ => "Enter target workspace:artifact or item URL",
    };

    /// <summary>True for workspace-only targets (bare GUID or workspace link); bad input is left to the run.</summary>
    private static bool IsCreateTarget(string target)
    {
        try
        {
            return EndpointParser.ParseTargetValues([target]) is { Count: > 0 } targets && targets.All(t => t.IsCreate);
        }
        catch (ParseException)
        {
            return !target.Contains(':', StringComparison.Ordinal);
        }
    }

    private string FilePrompt() => IsRole ? $"Enter roles file (stem or *{SemanticModelRoleFileSync.Suffix})" : _tool switch
    {
        ManifestKinds.DataflowGen1 => "Enter file (stem or model.json)",
        ManifestKinds.PaginatedReport => "Enter file (stem or .rdl)",
        ManifestKinds.Dataflow => "Enter folder (stem or *.Dataflow)",
        ManifestKinds.OrgApp => "Enter folder (stem or *.OrgApp)",
        ManifestKinds.VariableLibrary => "Enter folder (stem or *.VariableLibrary)",
        ManifestKinds.Environment => "Enter folder (stem or *.Environment)",
        ManifestKinds.Pipeline => "Enter folder (stem or *.DataPipeline)",
        ManifestKinds.Udf => "Enter folder (stem or *.UserDataFunction)",
        ManifestKinds.SemanticModel => "Enter folder (stem or *.SemanticModel)",
        ManifestKinds.Report => "Enter folder (stem or *.Report) or .pbix path",
        _ => "Enter file (stem, .ipynb, or *.Notebook folder)",
    };

    private void Repeat(string another, Action ask)
    {
        do
        {
            ask();
        }
        while (Confirm(another));
    }

    private string Select(string message, IReadOnlyList<(string Title, string Value)> choices, string defaultValue)
    {
        List<WizardChoice> all = [.. choices.Select((c, i) => new WizardChoice(c.Title, c.Value, Shortcuts[i])), new("← Back", BackValue, 'b')];
        return Answer(prompts.Choose(message, all, defaultValue, "(use arrow keys or 1-9; Esc/b back)"));
    }

    private bool Confirm(string message, bool defaultValue = false, bool allowBack = true)
    {
        List<WizardChoice> choices = [new("Yes", "Yes", 'y'), new("No", "No", 'n')];
        if (allowBack)
        {
            choices.Add(new("← Back", BackValue, 'b'));
        }

        var instruction = allowBack ? "(use arrow keys or y/n; Esc/b back)" : "(use arrow keys or y/n)";
        return Answer(prompts.Choose(message, choices, defaultValue ? "Yes" : "No", instruction)) == "Yes";
    }

    private string Text(string message, bool allowEmpty = false, bool allowBack = true)
    {
        while (true)
        {
            var value = Answer(prompts.Enter(message, allowBack)).Trim();
            if (value.Length > 0 || allowEmpty)
            {
                return value;
            }

            Echo.Line("Value required.");
        }
    }

    private static string Answer(string? value) => value is null or BackValue ? throw new WizardBackException() : value;
}
