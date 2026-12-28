using System.Text.Json.Nodes;
using FabricTools.Cli;
using FabricTools.Cli.Commands;
using FabricTools.Compat;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;
using FabricTools.Xmla;

namespace FabricTools.Tests;

/// <summary><c>semantic-model role export|compare|apply</c> with roles files.</summary>
[Collection(SerialConsoleTests.Name)]
public sealed class SemanticModelRoleFileTests : IDisposable
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Sm = "22222222-2222-2222-2222-222222222222";
    private const string Sm2 = "33333333-3333-3333-3333-333333333333";

    private static readonly RoleSpec Readers = new(
        "Readers",
        "Everyone",
        ModelAccess.Read,
        [new TablePermissionSpec("Region", "[Country] = \"UK\"")],
        [new MemberSpec("ann@contoso.com", "id-1", "AzureAD", "Auto")]);

    private readonly TempDir _tmp = new();
    private readonly string _cwd = Directory.GetCurrentDirectory();

    public SemanticModelRoleFileTests() => Directory.SetCurrentDirectory(_tmp.Path);

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_cwd);
        _tmp.Dispose();
    }

    private static string? NoEnv(string name) => null;

    /// <summary>Roles per model name; reads return them, change requests are recorded and succeed.</summary>
    private sealed class FakeRoles(Dictionary<string, List<RoleSpec>> models) : IXmlaRoleClient
    {
        public List<XmlaRolesRequest> Requests { get; } = [];

        public IEnumerable<XmlaRolesRequest> ChangeRequests => Requests.Where(r => !r.IsRead);

        public XmlaRolesResult Run(XmlaRolesRequest request, Action<string> enterStage)
        {
            Requests.Add(request);
            return request.IsRead
                ? new XmlaRolesResult(false, "Listed.", models[request.DatabaseName])
                : new XmlaRolesResult(true, $"Applied {request.Changes.Count} change(s).", []);
        }
    }

    private static MockHttp Http() => new(request =>
    {
        if (request.Path.EndsWith("/items", StringComparison.Ordinal) || request.Path.EndsWith("/semanticModels", StringComparison.Ordinal))
        {
            return MockHttp.Respond(200, new JsonObject
            {
                ["value"] = new JsonArray(
                    new JsonObject { ["id"] = Sm, ["displayName"] = "Sales", ["type"] = "SemanticModel" },
                    new JsonObject { ["id"] = Sm2, ["displayName"] = "Stock", ["type"] = "SemanticModel" }),
            });
        }

        return MockHttp.Respond(200, request.Path.Contains("/items/", StringComparison.Ordinal)
            ? new JsonObject { ["displayName"] = request.Path.EndsWith(Sm2, StringComparison.Ordinal) ? "Stock" : "Sales", ["type"] = "SemanticModel" }
            : new JsonObject { ["displayName"] = "Dev", ["type"] = "Workspace", ["capacityId"] = "cap" });
    });

    private static FakeRoles Models(List<RoleSpec>? sales = null, List<RoleSpec>? stock = null) =>
        new(new Dictionary<string, List<RoleSpec>> { ["Sales"] = sales ?? [Readers], ["Stock"] = stock ?? [] });

    private static int Run(
        FakeRoles roles,
        RoleFileAction action,
        string[]? origin = null,
        string[]? target = null,
        bool prune = false,
        bool includeMembers = false,
        bool dryRun = false,
        bool silent = true,
        Func<string, string?>? getEnv = null,
        string? manifest = null) =>
        SemanticModelRoleFileSync.RunRoleFileCommand(
            new SemanticModelRoleFileRequest
            {
                Action = action,
                OriginValues = origin,
                TargetValues = target,
                Prune = prune,
                IncludeMembers = includeMembers,
                DryRun = dryRun,
                Silent = silent,
                Manifest = manifest,
                GetEnv = getEnv ?? NoEnv,
            },
            roles,
            Http().Fabric,
            () => "secret-token");

    private string WriteRoles(string name, params RoleSpec[] roles) =>
        _tmp.Write(name, PyJson.Dumps(RoleJson.Document(roles)));

    [Fact]
    public void ExportWritesTheNormalizedFileWithoutMembers()
    {
        using var scope = new ConsoleScope();
        var roles = Models();
        Assert.Equal(ExitCodes.Ok, Run(roles, RoleFileAction.Export, origin: [$"{WS}:{Sm}"]));

        var text = File.ReadAllText(_tmp.Combine("Sales.roles.json"));
        Assert.Equal(SemanticModelRoleFileSync.FileText([Readers], includeMembers: false), text);
        Assert.DoesNotContain("members", text, StringComparison.Ordinal);
        Assert.Contains("Sales (2222222) in Dev (1111111): wrote 1 role(s) to Sales.roles.json", scope.Out.Output, StringComparison.Ordinal);
        Assert.Single(roles.Requests);
    }

    [Fact]
    public void ExportWithMembersKeepsThemInFull()
    {
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, Run(Models(), RoleFileAction.Export, origin: [$"{WS}:{Sm}"], target: ["out/sales"], includeMembers: true));
        var role = Assert.Single(SemanticModelRoleFileSync.LoadFile(_tmp.Combine("out", "sales.roles.json")));
        Assert.Equal(Readers.Members, role.Members);
    }

    [Fact]
    public void ExportOfSeveralModelsNamesEachFile()
    {
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, Run(Models(), RoleFileAction.Export, origin: [$"{WS}:*"]));
        Assert.True(File.Exists(_tmp.Combine("Sales.roles.json")));
        Assert.True(File.Exists(_tmp.Combine("Stock.roles.json")));

        Assert.Equal(ExitCodes.User, Run(Models(), RoleFileAction.Export, origin: [$"{WS}:*"], target: ["one.json"]));
        Assert.Contains("role export would write several models to one.json", Unwrapped(scope), StringComparison.Ordinal);
    }

    [Fact]
    public void ExportAsksBeforeOverwritingAndDryRunNeverConnects()
    {
        _tmp.Write("Sales.roles.json", "{}");
        using var scope = new ConsoleScope("n\n");
        var roles = Models();
        Assert.Equal(ExitCodes.User, Run(roles, RoleFileAction.Export, origin: [$"{WS}:{Sm}"], silent: false));
        Assert.Contains("About to overwrite local roles file(s):", scope.Out.Output, StringComparison.Ordinal);
        Assert.Equal("{}", File.ReadAllText(_tmp.Combine("Sales.roles.json")));

        Assert.Equal(ExitCodes.Ok, Run(roles, RoleFileAction.Export, origin: [$"{WS}:{Sm}"], dryRun: true));
        Assert.Contains(
            "[dry-run] would export roles of semantic model \"Sales\" (2222222) in Dev (1111111) to Sales.roles.json (will be overwritten)",
            scope.Out.Output,
            StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
    }

    [Fact]
    public void CompareReportsIdenticalAndDifferences()
    {
        using var scope = new ConsoleScope();
        var file = WriteRoles("roles.json", Readers with { Members = null });
        Assert.Equal(ExitCodes.Ok, Run(Models(sales: [Readers, new RoleSpec("Other")]), RoleFileAction.Compare, origin: [file], target: [$"{WS}:{Sm}"]));
        Assert.Contains("identical", scope.Out.Output, StringComparison.Ordinal);

        // Roles only on the model count with --prune; the model is the target side of the diff.
        Assert.Equal(ExitCodes.User, Run(Models(sales: [Readers, new RoleSpec("Other")]), RoleFileAction.Compare, origin: [$"{WS}:{Sm}"], target: [file], prune: true));
        Assert.Contains("differences", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("-      \"name\": \"Other\",", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplySendsThePlanAfterConfirm()
    {
        using var scope = new ConsoleScope("y\n");
        var file = WriteRoles("roles.json", Readers with { Members = null, ModelPermission = ModelAccess.ReadRefresh }, new RoleSpec("Admins", ModelPermission: ModelAccess.Administrator));
        var roles = Models();
        Assert.Equal(ExitCodes.Ok, Run(roles, RoleFileAction.Apply, origin: [file], target: [$"{WS}:{Sm}"], silent: false));

        Assert.Contains("About to change semantic-model roles via XMLA:", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("  - set ReadRefresh permission on role \"Readers\"", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("  - create role \"Admins\" with Administrator permission", scope.Out.Output, StringComparison.Ordinal);
        Assert.Equal<RoleChange>(
            [new CreateRole("Admins", null, ModelAccess.Administrator), new SetRoleProperties("Readers", null, ModelAccess.ReadRefresh)],
            Assert.Single(roles.ChangeRequests).Changes);
        Assert.Contains("Sales (2222222) in Dev (1111111): Applied 2 change(s).", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyBroadcastsAndSkipsModelsThatMatch()
    {
        using var scope = new ConsoleScope();
        var file = WriteRoles("roles.json", Readers);
        var roles = Models();
        Assert.Equal(ExitCodes.Ok, Run(roles, RoleFileAction.Apply, origin: [file], target: [$"{WS}:*"], includeMembers: true));
        Assert.Contains("Sales (2222222) in Dev (1111111): roles already match.", scope.Out.Output, StringComparison.Ordinal);
        var change = Assert.Single(roles.ChangeRequests);
        Assert.Equal("Stock", change.DatabaseName);
        Assert.Contains(new AddMember("Readers", "ann@contoso.com"), change.Changes);
    }

    [Fact]
    public void ApplyDryRunReadsButNeverChanges()
    {
        using var scope = new ConsoleScope();
        var file = WriteRoles("roles.json", Readers with { Members = null });
        var roles = Models(sales: [Readers, new RoleSpec("Old")]);
        Assert.Equal(ExitCodes.Ok, Run(roles, RoleFileAction.Apply, origin: [file], target: [$"{WS}:{Sm}"], prune: true, dryRun: true, getEnv: name => name == ReadOnlyGuard.ReadOnlyEnv ? "1" : null));
        Assert.Contains("[dry-run] would apply 1 role change(s) to semantic model \"Sales\" (2222222) in Dev (1111111):", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("  - delete role \"Old\" with its members and permissions", scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(roles.ChangeRequests);
        Assert.Single(roles.Requests);
    }

    [Fact]
    public void ApplyCopiesRolesFromAnotherModel()
    {
        using var scope = new ConsoleScope();
        var roles = Models();
        Assert.Equal(ExitCodes.Ok, Run(roles, RoleFileAction.Apply, origin: [$"{WS}:{Sm}"], target: [$"{WS}:{Sm2}"]));
        var change = Assert.Single(roles.ChangeRequests);
        Assert.Equal("Stock", change.DatabaseName);
        Assert.Equal<RoleChange>(
            [new CreateRole("Readers", "Everyone", ModelAccess.Read), new SetTableFilter("Readers", "Region", "[Country] = \"UK\"")],
            change.Changes);
    }

    [Fact]
    public void BadFilesFailBeforeAnyXmla()
    {
        using var scope = new ConsoleScope();
        var roles = Models();
        _tmp.Write("bad.roles.json", """{"roles": [{"name": "A", "modelPermission": "Write"}]}""");
        Assert.Equal(ExitCodes.User, Run(roles, RoleFileAction.Apply, origin: ["bad"], target: [$"{WS}:{Sm}"]));
        Assert.Equal(ExitCodes.User, Run(roles, RoleFileAction.Compare, origin: ["missing.json"], target: [$"{WS}:{Sm}"]));
        var err = Unwrapped(scope);
        Assert.Contains("invalid roles file bad.roles.json: roles[0].modelPermission: 'Write' is not one of", err, StringComparison.Ordinal);
        Assert.Contains("roles file not found: missing.json", err, StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
    }

    [Fact]
    public void ReadOnlyBlocksApply()
    {
        using var scope = new ConsoleScope();
        var roles = Models();
        var file = WriteRoles("roles.json", Readers);
        Assert.Equal(ExitCodes.User, Run(roles, RoleFileAction.Apply, origin: [file], target: [$"{WS}:{Sm}"], getEnv: name => name == ReadOnlyGuard.ReadOnlyEnv ? "1" : null));
        Assert.Contains("Refusing semantic-model role apply", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
    }

    [Fact]
    public void CommandLineReachesTheFileRunner()
    {
        using var scope = new ConsoleScope();
        var roles = Models();
        SemanticModelCommand.MakeClient = Http().Fabric;
        SemanticModelCommand.MakeRoleClient = () => roles;
        SemanticModelCommand.GetEnv = NoEnv;
        try
        {
            using var output = new StringWriter();
            Assert.Equal(ExitCodes.Ok, CliApp.Invoke(["semantic-model", "role", "export", "-o", $"{WS}:{Sm}", "-t", "dev", "-d"], output, output, NoEnv));
            Assert.Contains("to dev.roles.json (will be created)", scope.Out.Output, StringComparison.Ordinal);
            Assert.Equal(CliApp.UsageErrorCode, CliApp.Invoke(["semantic-model", "role", "export", "--prune", "-o", "x"], output, output, NoEnv));
            Assert.Contains("No such option: --prune", Echo.StripAnsi(output.ToString()), StringComparison.Ordinal);
            Assert.Empty(roles.Requests);
        }
        finally
        {
            SemanticModelCommand.MakeClient = null;
            SemanticModelCommand.MakeRoleClient = null;
            SemanticModelCommand.GetEnv = null;
        }
    }

    [Fact]
    public void ManifestEntriesKeepRoleOptions()
    {
        var file = WriteRoles("sales.roles.json", Readers);
        var built = Manifest.FromWorkItems(
            [new WorkItem(new Target(WS, Sm), file)], ManifestKinds.SemanticModelRole, ["Sales"], prune: true, includeMembers: true);
        var path = Manifest.Save(_tmp.Combine("roles"), built).Path;

        var raw = JsonNode.Parse(File.ReadAllText(path))!["entries"]![0]!.AsObject();
        Assert.Equal(
            (ManifestKinds.SemanticModelRole, "sales.roles.json", true, true),
            (raw["kind"]!.GetValue<string>(), raw["file"]!.GetValue<string>(), raw["prune"]!.GetValue<bool>(), raw["includeMembers"]!.GetValue<bool>()));
        var entry = Assert.Single(Manifest.Load(path).Entries);
        Assert.True(entry.Prune && entry.IncludeMembers);
        Assert.Contains(", prune, includeMembers", Manifest.FormatInspect(Manifest.Load(path)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"kind": "notebook", "workspaceId": "w", "file": "a.ipynb", "prune": true}""", "entries[0].prune is only allowed on semantic-model-role entries (not notebook)")]
    [InlineData("""{"kind": "semantic-model-role", "workspaceId": "w", "itemId": "i", "file": "a.json", "includeMembers": "yes"}""", "entries[0].includeMembers must be true or false")]
    public void ManifestRejectsBadRoleOptions(string entry, string expected)
    {
        var path = _tmp.Write("bad.ftdep", $$"""{"schemaVersion": 3, "kind": "pack", "entries": [{{entry}}]}""");
        Assert.StartsWith(expected, Assert.Throws<ManifestException>(() => Manifest.Load(path)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeployOrderPutsRolesBetweenModelsAndReports()
    {
        ManifestEntry Entry(string kind) => new(kind, WS, File: "x", ItemId: Sm);
        var ordered = Manifest.OrderPackEntries([Entry(ManifestKinds.Report), Entry(ManifestKinds.SemanticModelRole), Entry(ManifestKinds.SemanticModel)]);
        Assert.Equal([ManifestKinds.SemanticModel, ManifestKinds.SemanticModelRole, ManifestKinds.Report], ordered.Select(e => e.Kind));
    }

    [Fact]
    public void ManifestSavesTheCommandLineThenLoadsAlone()
    {
        using var scope = new ConsoleScope();
        var roles = Models();
        Assert.Equal(ExitCodes.Ok, Run(roles, RoleFileAction.Export, origin: [$"{WS}:{Sm}"], target: ["dev"], includeMembers: true, manifest: "roles"));
        Assert.Contains("Wrote manifest: roles.ftdep", scope.Out.Output, StringComparison.Ordinal);
        var entry = Assert.Single(Manifest.Load(_tmp.Combine("roles.ftdep")).Entries);
        Assert.Equal(
            new ManifestEntry(ManifestKinds.SemanticModelRole, WS, _tmp.Combine("dev.roles.json"), Sm, "Sales", IncludeMembers: true),
            entry with { Parameters = null });

        // -m alone: the saved entry is the source; the model already matches it, so nothing changes.
        Assert.Equal(ExitCodes.Ok, Run(roles, RoleFileAction.Apply, manifest: "roles"));
        Assert.Contains("Sales (2222222) in Dev (1111111): roles already match.", scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(roles.ChangeRequests);
    }

    [Fact]
    public void ManifestEntriesNeedAModel()
    {
        using var scope = new ConsoleScope();
        _tmp.Write("roles.ftdep", """{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "semantic-model-role", "workspaceId": "w", "file": "a.roles.json"}]}""");
        Assert.Equal(ExitCodes.User, Run(Models(), RoleFileAction.Apply, manifest: "roles"));
        Assert.Contains("entries[0] needs itemId (the semantic model)", Unwrapped(scope), StringComparison.Ordinal);
    }

    private string RolesPack()
    {
        var file = WriteRoles("sales.roles.json", Readers with { Members = null, ModelPermission = ModelAccess.ReadRefresh });
        var roles = Manifest.FromWorkItems([new WorkItem(new Target(WS, Sm), file)], ManifestKinds.SemanticModelRole, ["Sales"]);
        return Manifest.Save(_tmp.Combine("pack"), roles).Path;
    }

    private static int RunPack(CommandMode mode, string pack, FakeRoles roles, bool dryRun = false) =>
        PackRunner.RunPackCommand(
            new PackRequest { Mode = mode, Manifest = pack, Silent = true, DryRun = dryRun, GetEnv = NoEnv },
            Http().Fabric,
            null,
            () => roles,
            () => "secret-token");

    [Fact]
    public void PackAppliesComparesAndExportsRoleEntries()
    {
        using var scope = new ConsoleScope();
        var pack = RolesPack();
        var roles = Models();

        Assert.Equal(ExitCodes.User, RunPack(CommandMode.Compare, pack, roles));
        Assert.Contains("pack compare: semantic-model-role (1 entry)", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("differences", scope.Out.Output, StringComparison.Ordinal);

        Assert.Equal(ExitCodes.Ok, RunPack(CommandMode.Deploy, pack, roles));
        Assert.Equal<RoleChange>([new SetRoleProperties("Readers", null, ModelAccess.ReadRefresh)], Assert.Single(roles.ChangeRequests).Changes);

        Assert.Equal(ExitCodes.Ok, RunPack(CommandMode.Download, pack, roles));
        Assert.Equal(SemanticModelRoleFileSync.FileText([Readers], includeMembers: false), File.ReadAllText(_tmp.Combine("sales.roles.json")));
    }

    [Fact]
    public void PackDeleteSkipsRoleEntries()
    {
        using var scope = new ConsoleScope();
        var roles = Models();
        Assert.Equal(ExitCodes.Ok, RunPack(CommandMode.Delete, RolesPack(), roles, dryRun: true));
        Assert.Contains("pack delete: semantic-model-role skipped (1 entry; roles go with their model)", scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
    }

    [Fact]
    public void PackChecksRoleEntriesBeforeTheFirstKind()
    {
        using var scope = new ConsoleScope();
        _tmp.Write("model.SemanticModel/definition.pbism", "{}");
        _tmp.Write("model.SemanticModel/model.bim", "{}");
        var path = _tmp.Write("mixed.ftdep", """
            {"schemaVersion": 3, "kind": "pack", "entries": [
              {"kind": "semantic-model", "workspaceId": "11111111-1111-1111-1111-111111111111", "file": "model.SemanticModel"},
              {"kind": "semantic-model-role", "workspaceId": "11111111-1111-1111-1111-111111111111", "file": "sales.roles.json"}
            ]}
            """);
        var roles = Models();
        Assert.Equal(ExitCodes.User, RunPack(CommandMode.Deploy, path, roles));
        Assert.Contains("entries[0] needs itemId (the semantic model)", Unwrapped(scope), StringComparison.Ordinal);
        Assert.DoesNotContain("pack deploy: semantic-model", scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
    }

    private static string Unwrapped(ConsoleScope scope) =>
        string.Join(' ', scope.Err.Output.Split([' ', '\r', '\n', '│'], StringSplitOptions.RemoveEmptyEntries));
}
