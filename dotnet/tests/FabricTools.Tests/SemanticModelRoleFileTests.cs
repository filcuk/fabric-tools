using System.Text.Json.Nodes;
using FabricTools.Cli;
using FabricTools.Cli.Commands;
using FabricTools.Compat;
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
        Func<string, string?>? getEnv = null) =>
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

    private static string Unwrapped(ConsoleScope scope) =>
        string.Join(' ', scope.Err.Output.Split([' ', '\r', '\n', '│'], StringSplitOptions.RemoveEmptyEntries));
}
