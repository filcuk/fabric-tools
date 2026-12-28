using FabricTools.Cli;
using FabricTools.Interactive;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Platform;
using FabricTools.Setup;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;
using FabricTools.Xmla;

namespace FabricTools.Tests;

/// <summary>Ports test_interactive.py and test_console_ux.py, plus the terminal prompts.</summary>
[Collection(SerialConsoleTests.Name)]
public sealed class InteractiveTests : IDisposable
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Item = WS + ":22222222-2222-2222-2222-222222222222";
    private const string Back = "<back>";

    private static readonly string[] Shell = ["powershell", "fabric-tools"];
    private static readonly string[] HostOnly = ["openconsole", "fabric-tools"];
    private static readonly string[] Launcher = ["python", "fabric-tools"];

    private readonly TempDir _tmp = new();

    public void Dispose()
    {
        InteractiveMode.RunOverride = null;
        _tmp.Dispose();
    }

    /// <summary>Answers in order; selections must be offered, so a script cannot drift from the questions.</summary>
    private sealed class Script(params string[] answers) : IWizardPrompts
    {
        private readonly Queue<string> _answers = new(answers);

        public List<string> Asked { get; } = [];

        public int Left => _answers.Count;

        public string? Choose(string message, IReadOnlyList<WizardChoice> choices, string defaultValue, string instruction)
        {
            Asked.Add(message);
            Assert.Contains(choices, c => c.Value == defaultValue);
            Assert.Equal(choices.Count, choices.Select(c => c.Shortcut).Distinct().Count());
            var answer = _answers.Dequeue();
            return answer == Back ? null : choices.Single(c => c.Value == answer || c.Title == answer).Value;
        }

        public string? Enter(string message, bool allowBack)
        {
            Asked.Add(message);
            var answer = _answers.Dequeue();
            return answer == Back ? null : answer;
        }
    }

    private sealed record Outcome(
        int Code,
        string? Kind,
        SyncRequest? Request,
        KindOptions? Options,
        SemanticModelRoleRequest? Role,
        SemanticModelRoleFileRequest? RoleFile,
        string Text,
        Script Script);

    private static Outcome Run(params string[] answers)
    {
        using var scope = new ConsoleScope();
        var script = new Script(answers);
        (string? Kind, SyncRequest? Request, KindOptions? Options, SemanticModelRoleRequest? Role, SemanticModelRoleFileRequest? RoleFile) seen = default;
        var code = new Wizard(
            script,
            (kind, request, options) =>
            {
                seen = (kind, request, options, null, null);
                return ExitCodes.Ok;
            },
            role =>
            {
                seen = (null, null, null, role, null);
                return ExitCodes.Ok;
            },
            file =>
            {
                seen = (null, null, null, null, file);
                return ExitCodes.Ok;
            }).Run();
        Assert.Equal(0, script.Left);
        return new Outcome(code, seen.Kind, seen.Request, seen.Options, seen.Role, seen.RoleFile, Echo.StripAnsi(scope.Out.Output + scope.Err.Output), script);
    }

    [Fact]
    public void CompareFromFile()
    {
        var run = Run("notebook", "compare", "execute", "file", "./a.ipynb", Item, "No", "Yes", "Yes");
        Assert.StartsWith(Banner.Lines[0], run.Text, StringComparison.Ordinal);
        Assert.Contains(Banner.Subtitle, run.Text, StringComparison.Ordinal);
        Assert.Equal((ManifestKinds.Notebook, CommandMode.Compare), (run.Kind, run.Request!.Mode));
        Assert.Equal(["./a.ipynb"], run.Request.OriginValues);
        Assert.Equal([Item], run.Request.TargetValues);
        Assert.True(run.Options!.IgnoreOutputs);
        Assert.False(run.Request.DryRun);
        Assert.NotNull(run.Request.OnSuccess);
        Assert.DoesNotContain("silent:", run.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("notebook")]
    [InlineData("dataflow")]
    [InlineData("dataflow-gen1")]
    [InlineData("environment")]
    [InlineData("org-app")]
    [InlineData("variable-library")]
    [InlineData("udf")]
    [InlineData("semantic-model")]
    [InlineData("paginated-report")]
    public void DownloadEveryPlainKind(string tool)
    {
        var run = Run(tool, "download", "execute", Item, "No", "No", "Yes", "Yes");
        Assert.Equal((tool, CommandMode.Download), (run.Kind, run.Request!.Mode));
        Assert.Equal([Item], run.Request.OriginValues);
        Assert.Null(run.Request.TargetValues);
        Assert.True(run.Request.Silent);
        Assert.NotNull(run.Request.OnSuccess);
    }

    [Fact]
    public void DryRunDownloadWithLocalPath()
    {
        var run = Run("notebook", "download", "dry_both", Item, "No", "Yes", "./a.ipynb", "Yes");
        Assert.True(run.Request!.DryRun);
        Assert.Equal(["./a.ipynb"], run.Request.TargetValues);
        Assert.NotNull(run.Request.OnSuccess);
        Assert.NotNull(Run("notebook", "download", "dry_both", Item, "No", "No", "Yes").Request!.OnSuccess);
        Assert.Null(Run("notebook", "download", "dry_targets", Item, "No", "Yes").Request!.OnSuccess);
    }

    [Fact]
    public void DeployCreatesWithNamesPerTarget()
    {
        var run = Run("notebook", "deploy", "execute", "file", "a", WS, "", "Yes", "b", WS, "Second", "No", "No", "Yes", "map.json", "No", "Yes");
        Assert.Equal([WS, WS], run.Request!.TargetValues);
        Assert.Equal(["a", "b"], run.Request.OriginValues);
        Assert.Equal([null, "Second"], run.Request.Names);
        Assert.Equal(["map.json"], run.Request.RemapValues);
        Assert.Contains("(from source), Second", run.Text, StringComparison.Ordinal);
        Assert.Contains("--remap / -r", run.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void DeployLinkTargetsAskForNamesOnlyWhenCreating()
    {
        var link = $"{WS}/notebooks/22222222-2222-2222-2222-222222222222";
        var overwrite = Run("notebook", "deploy", "execute", "file", "a", link, "No", "No", "Yes", "map.json", "No", "Yes");
        Assert.Equal([link], overwrite.Request!.TargetValues);
        Assert.DoesNotContain("Display name for create", string.Join("\n", overwrite.Script.Asked), StringComparison.Ordinal);

        var workspace = $"https://app.fabric.microsoft.com/groups/{WS}/list";
        var create = Run("notebook", "deploy", "execute", "file", "a", workspace, "Named", "No", "No", "Yes", "map.json", "No", "Yes");
        Assert.Equal(["Named"], create.Request!.Names);
    }

    [Fact]
    public void KindOptionsReachTheRunner()
    {
        var pipeline = Run("pipeline", "deploy", "execute", "origin", Item, Item, "No", "No", "Yes", "No", "Yes");
        Assert.True(pipeline.Options!.IncludeSchedules);
        Assert.Equal([Item], pipeline.Request!.OriginValues);
        Assert.Null(pipeline.Request.Names);
        Assert.True(Run("dataflow", "deploy", "execute", "file", "x", Item, "No", "No", "Yes", "No", "Yes").Options!.Publish);
        Assert.True(Run("report", "download", "execute", Item, "No", "No", "No", "Yes", "Yes").Options!.ExcludeModel);
    }

    [Fact]
    public void DeleteNeverOffersAManifest()
    {
        var run = Run("notebook", "delete", "execute", Item, "Yes", Item, "No", "No", "Yes");
        Assert.Equal(CommandMode.Delete, run.Request!.Mode);
        Assert.Equal([Item, Item], run.Request.TargetValues);
        Assert.Null(run.Request.OnSuccess);
    }

    private static Outcome RunRole(string action, params string[] answers) =>
        Run(["semantic-model", "roles (RLS / OLS)", action, .. answers]);

    [Fact]
    public void RoleActivities()
    {
        var list = RunRole("list roles", "execute", Item, "No", "No", "Yes").Role!;
        Assert.Equal((XmlaRoleAction.List, false), (list.Action, list.DryRun));
        var add = RunRole("add member", "dry_targets", Item, "No", "Reader", "a@b.c", "Yes").Role!;
        Assert.Equal((XmlaRoleAction.MemberAdd, "Reader", "a@b.c", true), (add.Action, add.RoleName, add.MemberName, add.DryRun));
        Assert.Equal(XmlaRoleAction.MemberRemove, RunRole("remove member", "execute", Item, "No", "R", "m", "Yes", "Yes").Role!.Action);
    }

    [Fact]
    public void RoleChangeActivities()
    {
        var create = RunRole("create role", "execute", Item, "No", "Sales", "", "ReadRefresh", "No", "Yes");
        Assert.Equal(
            (XmlaRoleAction.RoleCreate, "Sales", null, "ReadRefresh", false),
            (create.Role!.Action, create.Role.RoleName, create.Role.Description, create.Role.Permission, create.Role.Silent));
        Assert.Contains("permission:", create.Text, StringComparison.Ordinal);

        Assert.Equal(XmlaRoleAction.RoleDelete, RunRole("delete role", "dry_targets", Item, "No", "Old", "Yes").Role!.Action);

        var rename = RunRole("rename role", "dry_targets", Item, "No", "A", "B", "Yes").Role!;
        Assert.Equal((XmlaRoleAction.RoleRename, "A", "B"), (rename.Action, rename.RoleName, rename.NewName));

        var filter = RunRole("set table filter (RLS)", "dry_targets", Item, "No", "R", "Sales", "[Country] = \"UK\"", "Yes").Role!;
        Assert.Equal((XmlaRoleAction.FilterSet, "Sales", "[Country] = \"UK\""), (filter.Action, filter.Table, filter.Expression));
        Assert.Equal(XmlaRoleAction.FilterClear, RunRole("clear table filter", "dry_targets", Item, "No", "R", "Sales", "Yes").Role!.Action);

        var ols = RunRole("set object-level security (OLS)", "dry_targets", Item, "No", "R", "Sales", "Margin", "none", "Yes").Role!;
        Assert.Equal((XmlaRoleAction.OlsSet, "Sales", "Margin", "none"), (ols.Action, ols.Table, ols.Column, ols.Access));
        var clear = RunRole("clear object-level security", "dry_targets", Item, "No", "R", "Sales", "", "Yes").Role!;
        Assert.Equal((XmlaRoleAction.OlsClear, null, null), (clear.Action, clear.Column, clear.Access));
    }

    [Fact]
    public void RoleSetNeedsSomethingToChange()
    {
        var run = RunRole("set role description / permission", "dry_targets", Item, "No", "R", "", "(keep)", "", "Administrator", "Yes");
        Assert.Contains("Change the description, the permission or both.", run.Text, StringComparison.Ordinal);
        Assert.Equal((XmlaRoleAction.RoleSet, null, "Administrator"), (run.Role!.Action, run.Role.Description, run.Role.Permission));
    }

    [Fact]
    public void RoleFileActivities()
    {
        var export = RunRole("export roles to a file", "execute", Item, "No", "dev", "Yes", "No", "No", "Yes").RoleFile!;
        Assert.Equal((RoleFileAction.Export, true, false, null), (export.Action, export.IncludeMembers, export.Silent, export.Manifest));
        Assert.Equal([Item], export.OriginValues);
        Assert.Equal(["dev"], export.TargetValues);
        Assert.Null(RunRole("export roles to a file", "dry_targets", Item, "No", "", "No", "No", "Yes").RoleFile!.TargetValues);

        var compare = RunRole("compare roles with a file or model", "execute", "file", "dev", Item, "No", "Yes", "No", "No", "Yes");
        Assert.Equal((RoleFileAction.Compare, true, false), (compare.RoleFile!.Action, compare.RoleFile.Prune, compare.RoleFile.IncludeMembers));
        Assert.Equal(["dev"], compare.RoleFile.OriginValues);
        Assert.Equal([Item], compare.RoleFile.TargetValues);
        Assert.DoesNotContain("silent:", compare.Text, StringComparison.Ordinal);
        Assert.Contains("Enter roles file (stem or *.roles.json)", compare.Script.Asked);

        var stem = _tmp.Combine("roles");
        var apply = RunRole("apply roles from a file or model", "execute", "origin", Item, Item, "No", "Yes", "Yes", "Yes", "Yes", stem, "Yes").RoleFile!;
        Assert.Equal((RoleFileAction.Apply, true, true, true, stem), (apply.Action, apply.Prune, apply.IncludeMembers, apply.Silent, apply.Manifest));
        Assert.Equal([Item], apply.OriginValues);
        Assert.Equal([Item], apply.TargetValues);
    }

    [Fact]
    public void RoleManifestAsksBeforeReplacing()
    {
        var stem = _tmp.Combine("roles");
        _tmp.Write("roles.ftdep", "{}");
        Assert.Null(RunRole("export roles to a file", "execute", Item, "No", "", "No", "No", "Yes", stem, "No", "Yes").RoleFile!.Manifest);
        Assert.Equal(stem, RunRole("export roles to a file", "execute", Item, "No", "", "No", "No", "Yes", stem, "Yes", "Yes").RoleFile!.Manifest);
    }

    [Fact]
    public void BackReturnsToThePreviousStepThatApplies()
    {
        var run = Run("notebook", "deploy", Back, "download", "execute", Back, "dry_targets", Item, "No", "Yes");
        Assert.Equal(CommandMode.Download, run.Request!.Mode);
        Assert.Equal(
            ["Select tool", "Select activity", "How should this run?", "Select activity", "How should this run?", "Enter target workspace:artifact or item URL", "How should this run?"],
            run.Script.Asked[..7]);

        // From the inputs of a download the source step is skipped; a deploy goes back to it.
        var deploy = Run("notebook", "deploy", "execute", "file", Back, "origin", Item, Item, "No", "No", "No", "Yes");
        Assert.Equal([Item], deploy.Request!.OriginValues);
    }

    [Fact]
    public void LeavingEarlyAborts()
    {
        foreach (var run in new[] { Run(Back), Run("notebook", "delete", "execute", Item, "No", "No", "No") })
        {
            Assert.Equal(ExitCodes.User, run.Code);
            Assert.Null(run.Request);
            Assert.Contains("Aborted by user.", run.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EmptyAnswersAreAskedAgain() =>
        Assert.Contains("Value required.", Run("notebook", "delete", "execute", " ", Item, "No", "No", "Yes").Text, StringComparison.Ordinal);

    private static string Offer(string kind, SyncSuccess success, params string[] answers)
    {
        using var scope = new ConsoleScope();
        var script = new Script([kind, "download", "execute", Item, "No", "No", .. kind == "report" ? ["No"] : Array.Empty<string>(), "No", "Yes", .. answers]);
        new Wizard(
            script,
            (_, request, _) =>
            {
                request.OnSuccess!(success);
                return ExitCodes.Ok;
            },
            _ => ExitCodes.Ok,
            _ => ExitCodes.Ok).Run();
        Assert.Equal(0, script.Left);
        return scope.Out.Output + scope.Err.Output;
    }

    [Fact]
    public void SavesAManifest()
    {
        var stem = _tmp.Combine("deploy");
        List<WorkItem> items = [new(new Target(WS, "22222222-2222-2222-2222-222222222222"), _tmp.Write("a.ipynb", "{}"))];
        var success = new SyncSuccess(items, ["A"], null, null);
        Assert.Contains("Wrote manifest:", Offer("notebook", success, "Yes", stem, "No"), StringComparison.Ordinal);
        Assert.Equal("A", Manifest.Load(stem + ".ftdep").Entries.Single().DisplayName);

        Offer("notebook", new SyncSuccess(items, ["B"], null, null), "Yes", stem, "No");
        Assert.Equal("A", Manifest.Load(stem + ".ftdep").Entries.Single().DisplayName);
        Offer("notebook", success, "No");

        var map = _tmp.Write("map.json", "{}");
        Offer("notebook", success, "Yes", _tmp.Combine("mapped"), "Yes", map);
        Assert.Contains("map.json", File.ReadAllText(_tmp.Combine("mapped.ftdep")), StringComparison.Ordinal);

        const string Model = "33333333-3333-3333-3333-333333333333";
        Offer("report", new SyncSuccess(items, null, [new OpResult(true, "ok") { SemanticModelId = Model }], null), "Yes", _tmp.Combine("r"));
        Assert.Equal(Model, Manifest.Load(_tmp.Combine("r.ftdep")).Entries.Single().SemanticModelId);
    }

    private static ConsoleWizardPrompts Keys(int width, params object[] keys)
    {
        var queue = new Queue<ConsoleKeyInfo>(keys.SelectMany(k => k switch
        {
            string text => text.Select(c => new ConsoleKeyInfo(c, ConsoleKey.None, false, false, false)),
            ConsoleKeyInfo info => [info],
            _ => [new ConsoleKeyInfo('\0', (ConsoleKey)k, false, false, false)],
        }));
        return new ConsoleWizardPrompts(queue.Dequeue, () => width);
    }

    private static readonly WizardChoice[] Abc = [new("Alpha", "a", '1'), new("Beta", "b2", '2'), new("← Back", "__back__", 'b')];

    [Fact]
    public void SelectionKeys()
    {
        using var scope = new ConsoleScope();
        string? Pick(params object[] keys) => Keys(80, keys).Choose("Pick", Abc, "a", "(hint)");
        Assert.Equal("a", Pick(ConsoleKey.Enter));
        Assert.Equal("b2", Pick(ConsoleKey.DownArrow, ConsoleKey.Enter));
        Assert.Equal("b2", Pick("2", ConsoleKey.Enter));
        Assert.Equal("a", Pick(ConsoleKey.End, ConsoleKey.DownArrow, ConsoleKey.Enter));
        Assert.Null(Pick(ConsoleKey.UpArrow, ConsoleKey.Enter));
        Assert.Null(Pick("B", ConsoleKey.Enter));
        Assert.Null(Pick(ConsoleKey.Escape));
        Assert.Contains("? Pick Alpha", Echo.StripAnsi(scope.Out.Output), StringComparison.Ordinal);
    }

    [Fact]
    public void TextKeys()
    {
        using var scope = new ConsoleScope();
        string? Type(params object[] keys) => Keys(20, keys).Enter("Name", allowBack: true);
        Assert.Equal("abc", Type("abd", ConsoleKey.Backspace, "c", ConsoleKey.Enter));
        Assert.Equal("Xbc", Type("abc", ConsoleKey.Home, ConsoleKey.Delete, "X", ConsoleKey.Enter));
        Assert.Equal("a-bc", Type("abc", ConsoleKey.LeftArrow, ConsoleKey.LeftArrow, "-", ConsoleKey.End, ConsoleKey.Enter));
        Assert.Equal(Item, Type(Item, ConsoleKey.Enter));
        Assert.Null(Type("abc", ConsoleKey.Escape));
        Assert.Equal("x", Keys(80, ConsoleKey.Escape, "x", ConsoleKey.Enter).Enter("Name", allowBack: false));
    }

    [Fact]
    public void CtrlCAborts()
    {
        using var scope = new ConsoleScope();
        var ctrlC = new ConsoleKeyInfo('\u0003', ConsoleKey.C, false, false, control: true);
        Assert.Equal(ExitCodes.User, Assert.Throws<SyncExitException>(() => Keys(80, ctrlC).Choose("Pick", Abc, "a", "")).Code);
        Assert.Equal(ExitCodes.User, Assert.Throws<SyncExitException>(() => Keys(80, "x", ctrlC).Enter("Name", true)).Code);
        Assert.Contains("Aborted by user.", scope.Err.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DoubleClickDetection()
    {
        Assert.True(ConsoleWindow.IsAlone("explorer", [], "fabric-tools"));
        Assert.False(ConsoleWindow.IsAlone("powershell", Shell, "fabric-tools"));
        Assert.True(ConsoleWindow.IsAlone("windowsterminal", HostOnly, "fabric-tools"));
        Assert.False(ConsoleWindow.IsAlone("python", Launcher, "fabric-tools"));
        Assert.False(ConsoleWindow.IsAlone(null, [], "fabric-tools"));
    }

    [Fact]
    public void CommandLine()
    {
        var runs = 0;
        InteractiveMode.RunOverride = () => ++runs;
        (int Code, string Text) Invoke(Func<string, string?> env, params string[] args)
        {
            using var output = new StringWriter();
            var code = CliApp.Invoke(args, output, output, env);
            return (code, Echo.StripAnsi(output.ToString()));
        }

        Assert.Equal(1, Invoke(_ => null, "-i").Code);
        Assert.Equal(2, Invoke(_ => null, "--interactive").Code);
        var combined = Invoke(_ => null, "-i", "manifest", "list");
        Assert.Equal(ExitCodes.User, combined.Code);
        Assert.Contains("Do not combine --interactive", combined.Text, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.User, Invoke(name => name == "FABRIC_TOOLS_ENDPOINT" ? "http://example.com" : null, "-i").Code);
        Assert.Equal(2, runs);
        Assert.Contains("--interactive", Invoke(_ => null, "--help").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void UpdateNoticeFollowsTheWizard()
    {
        InteractiveMode.RunOverride = () => ExitCodes.Ok;
        var cache = new UpdateCache(_tmp.Combine("check.json"));
        var today = new DateOnly(2026, 9, 10);
        cache.Save(new UpdateCheckResult("0.2.0", "0.3.0", true, null, "v0.3.0"), today);
        using var output = new StringWriter();
        CliApp.Invoke(["-i"], output, output, _ => null, new BackgroundUpdateCheck(cache, null, "0.2.0", today, _ => null));
        Assert.Contains("Update available: 0.3.0", Echo.StripAnsi(output.ToString()), StringComparison.Ordinal);
    }
}
