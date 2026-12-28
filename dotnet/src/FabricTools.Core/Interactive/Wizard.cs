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
    Func<SemanticModelRoleRequest, int> runRole)
{
    internal const string BackValue = "__back__";

    private const string RoleList = "role_list";
    private const string RoleMemberAdd = "role_member_add";
    private const string RoleMemberRemove = "role_member_remove";
    private const string Execute = "execute";
    private const string DryBoth = "dry_both";
    private const string DryTargets = "dry_targets";
    private const string DryFiles = "dry_files";
    private const string Shortcuts = "1234567890acdefghi";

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
    private string? _roleName;
    private string? _memberName;

    private bool IsRole => _activity is RoleList or RoleMemberAdd or RoleMemberRemove;

    private bool IsDryRun => _runMode != Execute;

    private bool IsDelete => _activity == "delete";

    private bool IsCompare => _activity == "compare";

    private bool IsDeploy => _activity == "deploy";

    /// <summary>Only a deploy or compare that reads both sides can take its content from a file or from another item.</summary>
    private bool AsksForSource => !IsRole && (IsDeploy || IsCompare) && _runMode is Execute or DryBoth;

    /// <summary>Ask, run and return the exit code.</summary>
    public int Run()
    {
        try
        {
            Banner.Print(Banner.Subtitle);
            Echo.Line(string.Empty);
            Echo.Line("Use arrow keys or 1-9 + Enter to select. Esc or ← Back goes to the previous step. Ctrl+C cancels.\n");
            Ask();
            return IsRole ? runRole(RoleRequest()) : runKind(_tool, SyncRequestFromAnswers(), _options);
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
            choices.AddRange([.. new[] { RoleList, RoleMemberAdd, RoleMemberRemove }.Select(a => (ActivityLabel(a), a))]);
        }

        _activity = Select("Select activity", choices, "download");
    }

    private void AskRunMode()
    {
        var execute = _activity switch
        {
            RoleList => "list RLS roles",
            RoleMemberAdd => "add RLS member",
            RoleMemberRemove => "remove RLS member",
            _ => _activity,
        };
        List<(string, string)> choices = [($"Execute ({execute})", Execute)];
        if (!IsRole && !IsDelete)
        {
            choices.Add(("Dry-run: validate targets and sources", DryBoth));
        }

        choices.Add(("Dry-run: validate remote targets only", DryTargets));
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
            [("Local file / folder", "file"), ($"{service} origin (workspace:artifact)", "origin")],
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
        (_silent, _options, _remaps, _roleName, _memberName) = (false, new KindOptions(), null, null, null);
        if (_activity is RoleMemberAdd or RoleMemberRemove)
        {
            _roleName = Text("RLS role name");
            _memberName = Text("Member UPN or Entra group display name");
        }

        if (!IsDryRun && !IsCompare)
        {
            _silent = Confirm("Silent mode (skip confirmation prompts)?");
        }

        if (!IsRole)
        {
            AskKindOptions();
        }

        PrintSummary();
    }

    private void AskKindOptions()
    {
        if (_tool == ManifestKinds.Notebook && IsCompare && !IsDryRun)
        {
            _options = _options with { IgnoreOutputs = Confirm("Ignore notebook cell outputs in .ipynb diffs?") };
        }

        if (_tool == ManifestKinds.Report && !IsDelete)
        {
            _options = _options with { Independent = Confirm("Independent (report only — do not join semantic model)?") };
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
            ("activity", ActivityLabel(_activity)),
            ("dry-run", YesNo(IsDryRun)),
            ("silent", IsCompare ? null : YesNo(_silent)),
            ("targets", string.Join(", ", _targets)),
            ("files", string.Join(", ", _files)),
            ("origins", string.Join(", ", _origins)),
            ("names", _names.Any(n => n is not null) ? string.Join(", ", _names.Select(n => n ?? "(from source)")) : null),
            ("role", _roleName),
            ("member", _memberName),
            ("ignore-outputs", _options.IgnoreOutputs ? "yes" : null),
            ("independent", _tool == ManifestKinds.Report && !IsDelete ? YesNo(_options.Independent) : null),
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
        Action = _activity switch
        {
            RoleMemberAdd => XmlaRoleAction.MemberAdd,
            RoleMemberRemove => XmlaRoleAction.MemberRemove,
            _ => XmlaRoleAction.List,
        },
        TargetValues = _targets,
        RoleName = _roleName,
        MemberName = _memberName,
        Silent = _silent,
        DryRun = IsDryRun,
    };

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

    private string FilePrompt() => _tool switch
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

    private static string ActivityLabel(string activity) => activity switch
    {
        RoleList => "RLS: list roles",
        RoleMemberAdd => "RLS: add member",
        RoleMemberRemove => "RLS: remove member",
        _ => activity,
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
