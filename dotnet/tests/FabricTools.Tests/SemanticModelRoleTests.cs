using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Auth;
using FabricTools.Cli;
using FabricTools.Cli.Commands;
using FabricTools.Clients;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;
using FabricTools.Xmla;

namespace FabricTools.Tests;

/// <summary>XMLA role members: addresses, limits, watchdog and command flow (ports tests/test_xmla_roles.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class SemanticModelRoleTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Sm = "22222222-2222-2222-2222-222222222222";
    private const string Sm2 = "33333333-3333-3333-3333-333333333333";
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(150);

    private static string? NoEnv(string name) => null;

    private static Func<string, string?> Env(params (string Name, string Value)[] values) =>
        name => values.FirstOrDefault(v => v.Name == name).Value;

    private static string Jwt(JsonObject claims) =>
        $"hdr.{Convert.ToBase64String(Encoding.UTF8.GetBytes(claims.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.sig";

    /// <summary>Scripted tabular client; <c>Handler</c> sees the request and the stage callback.</summary>
    private sealed class FakeRoles(Func<XmlaRolesRequest, Action<string>, XmlaRolesResult>? handler = null) : IXmlaRoleClient
    {
        public List<XmlaRolesRequest> Requests { get; } = [];

        public XmlaRolesResult Run(XmlaRolesRequest request, Action<string> enterStage)
        {
            Requests.Add(request);
            enterStage(XmlaStages.Connecting);
            return handler?.Invoke(request, enterStage)
                ?? new XmlaRolesResult(true, "Done.", [new RoleSpec("Readers", Members: [])]);
        }
    }

    private static MockHttp Http(string? capacity = "cap", string type = "SemanticModel", string? modelName = "Sales") => new(request =>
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
            ? new JsonObject { ["displayName"] = request.Path.EndsWith(Sm2, StringComparison.Ordinal) ? "Stock" : modelName, ["type"] = type }
            : new JsonObject { ["displayName"] = "Dev", ["type"] = "Workspace", ["capacityId"] = capacity });
    });

    private static int Run(
        IXmlaRoleClient roles,
        XmlaRoleAction action,
        MockHttp? http = null,
        bool silent = true,
        bool dryRun = false,
        string target = WS + ":" + Sm,
        string? filter = null,
        Func<string, string?>? getEnv = null,
        Func<string>? getToken = null,
        CancellationToken cancel = default) =>
        SemanticModelRoleSync.RunSemanticModelRoleCommand(
            new SemanticModelRoleRequest
            {
                Action = action,
                TargetValues = [target],
                NameFilter = filter,
                RoleName = action == XmlaRoleAction.List ? null : "Readers",
                MemberName = action == XmlaRoleAction.List ? null : "user@contoso.com",
                Silent = silent,
                DryRun = dryRun,
                GetEnv = getEnv ?? NoEnv,
            },
            roles,
            (http ?? Http()).Fabric,
            getToken ?? (() => "secret-token"),
            cancel);

    private static string Unwrapped(ConsoleScope scope) =>
        string.Join(' ', scope.Err.Output.Split([' ', '\r', '\n', '│'], StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void ConnectionEncodesSegments() =>
        Assert.Equal("powerbi://api.powerbi.com/v1.0/myorg/Sales%20Workspace", XmlaRoles.WorkspaceConnection("Sales Workspace"));

    [Fact]
    public void PersonalConnectionUsesV2()
    {
        Assert.Equal(
            "powerbi://api.powerbi.com/v2.0/tenant/home/myworkspace/user%40contoso.com",
            XmlaRoles.WorkspaceConnection("My workspace", "Personal", "tenant", "user@contoso.com"));
        var exc = Assert.Throws<XmlaRolesException>(() => XmlaRoles.WorkspaceConnection("My workspace", "Personal"));
        Assert.Equal("personal_workspace_xmla", exc.Code);
    }

    [Theory]
    [InlineData(null, "My workspace", true)]
    [InlineData("Personal", null, true)]
    [InlineData(null, "Sales", false)]
    public void PersonalWorkspaceByTypeOrName(string? type, string? name, bool expected) =>
        Assert.Equal(expected, XmlaRoles.IsPersonalWorkspace(type, name));

    [Fact]
    public void ConnectionStringQuotesSeparators()
    {
        Assert.Equal("Data Source=http://x;Initial Catalog=Sales Model;Connect Timeout=15", XmlaRoles.ConnectionString("http://x", "Sales Model", 15));
        Assert.Equal(
            "Data Source=http://x;Initial Catalog=\"A\"\"B;Data Source=evil\";Connect Timeout=15",
            XmlaRoles.ConnectionString("http://x", "A\"B;Data Source=evil", 15));
    }

    [Fact]
    public void OwnerPrefersObjectId()
    {
        Assert.Equal(("t", "o"), XmlaRoles.PersonalWorkspaceOwner(Jwt(new JsonObject { ["tid"] = "t", ["upn"] = "u@x", ["oid"] = "o" })));
        Assert.Equal(("t", "u@x"), XmlaRoles.PersonalWorkspaceOwner(Jwt(new JsonObject { ["tid"] = "t", ["upn"] = "u@x" })));
        Assert.Empty(XmlaRoles.AccessTokenClaims("opaque"));
        Assert.Empty(XmlaRoles.AccessTokenClaims("a.!!.c"));
        Assert.Contains("tid", Assert.Throws<XmlaRolesException>(() => XmlaRoles.PersonalWorkspaceOwner("opaque")).Message, StringComparison.Ordinal);
        Assert.Contains(
            "UPN", Assert.Throws<XmlaRolesException>(() => XmlaRoles.PersonalWorkspaceOwner(Jwt(new JsonObject { ["tid"] = "t" }))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CapacityPreflight()
    {
        XmlaRoles.EnsureWorkspaceSupportsXmla(new JsonObject { ["displayName"] = "Dev", ["capacityId"] = "c" });
        var personal = Assert.Throws<XmlaRolesException>(() => XmlaRoles.EnsureWorkspaceSupportsXmla(
            new JsonObject { ["displayName"] = "My workspace", ["type"] = "Personal", ["capacityId"] = null }));
        Assert.Equal("xmla_capacity_required", personal.Code);
        Assert.StartsWith("Personal workspace 'My workspace' is not assigned", personal.Message, StringComparison.Ordinal);
        var shared = Assert.Throws<XmlaRolesException>(() => XmlaRoles.EnsureWorkspaceSupportsXmla(new JsonObject { ["displayName"] = "Dev" }));
        Assert.StartsWith("Workspace 'Dev' has no capacityId", shared.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Timeouts()
    {
        Assert.Equal(25, XmlaRoles.ResolveTimeoutSeconds(NoEnv));
        Assert.Equal(15, XmlaRoles.ResolveConnectTimeoutSeconds(120, NoEnv));
        Assert.Equal(25, XmlaRoles.ResolveConnectTimeoutSeconds(30, Env((XmlaRoles.ConnectTimeoutEnv, "90"))));
        Assert.Equal(5, XmlaRoles.ResolveConnectTimeoutSeconds(2, NoEnv));
        Assert.Equal(
            "FABRIC_TOOLS_XMLA_TIMEOUT must be a positive number of seconds (got 'soon').",
            Assert.Throws<XmlaRolesException>(() => XmlaRoles.ResolveTimeoutSeconds(Env((XmlaRoles.TimeoutEnv, "soon")))).Message);
        Assert.Equal(
            "FABRIC_TOOLS_XMLA_TIMEOUT must be > 0 (got -1.0).",
            Assert.Throws<XmlaRolesException>(() => XmlaRoles.ResolveTimeoutSeconds(Env((XmlaRoles.TimeoutEnv, "-1")))).Message);
    }

    [Fact]
    public void StageWording()
    {
        Assert.Equal("connecting via XMLA", XmlaStages.ActionText("connecting"));
        Assert.Equal("custom step", XmlaStages.ActionText("custom_step"));
    }

    [Fact]
    public void WatchdogReportsStagesOnTheCallingThread()
    {
        var stages = new List<string>();
        var caller = Environment.CurrentManagedThreadId;
        var result = XmlaWatchdog.Run(
            enter =>
            {
                enter("connecting");
                enter("loading_model");
                return new XmlaRolesResult(false, "ok", []);
            },
            Long,
            Long,
            stage =>
            {
                Assert.Equal(caller, Environment.CurrentManagedThreadId);
                stages.Add(stage);
            });
        Assert.Equal("ok", result.Message);
        Assert.Equal(["connecting", "loading_model"], stages);
    }

    [Fact]
    public void WatchdogStopsAHungConnectAndNeverSaves()
    {
        using var release = new ManualResetEventSlim();
        using var ended = new ManualResetEventSlim();
        var saved = false;
        var exc = Assert.Throws<XmlaRolesException>(() => XmlaWatchdog.Run(
            enter =>
            {
                try
                {
                    enter(XmlaStages.Connecting);
                    release.Wait(Long);
                    enter(XmlaStages.Saving);
                    saved = true;
                    return new XmlaRolesResult(true, "late", []);
                }
                finally
                {
                    ended.Set();
                }
            },
            Short,
            Long));
        Assert.Equal(("connect_failed", "connecting"), (exc.Code, exc.Stage));
        release.Set();
        Assert.True(ended.Wait(Long));
        Assert.False(saved);
    }

    [Theory]
    [InlineData(XmlaStages.LoadingModel, false)]
    [InlineData(XmlaStages.Saving, true)]
    public void WatchdogTimeoutSaysWhenTheChangeMayBeSaved(string stage, bool mayBeSaved)
    {
        using var release = new ManualResetEventSlim();
        var exc = Assert.Throws<XmlaRolesException>(() => XmlaWatchdog.Run(
            enter =>
            {
                enter(stage);
                release.Wait(Long);
                return new XmlaRolesResult(true, "late", []);
            },
            Short,
            Short));
        release.Set();
        Assert.Equal(("timeout", stage), (exc.Code, exc.Stage));
        Assert.StartsWith($"XMLA role operation timed out after 0.15s during stage '{stage}'", exc.Message, StringComparison.Ordinal);
        Assert.Equal(mayBeSaved, exc.Message.Contains("may still have been saved", StringComparison.Ordinal));
    }

    [Fact]
    public void WatchdogCancelAndUnexpectedErrors()
    {
        using var cancel = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var exc = Assert.Throws<XmlaRolesException>(() => XmlaWatchdog.Run(
            enter =>
            {
                enter(XmlaStages.Connecting);
                release.Wait(Long);
                return new XmlaRolesResult(false, "late", []);
            },
            Long,
            Long,
            _ => cancel.Cancel(),
            cancel.Token));
        release.Set();
        Assert.Equal(("cancelled", "Aborted by user."), (exc.Code, exc.Message));

        var unexpected = Assert.Throws<XmlaRolesException>(() => XmlaWatchdog.Run(_ => throw new InvalidOperationException("boom"), Long, Long));
        Assert.Equal(("unexpected", "boom"), (unexpected.Code, unexpected.Message));
    }

    [Fact]
    public void ListPrintsRolesAndPassesTheRequest()
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        Assert.Equal(ExitCodes.Ok, Run(roles, XmlaRoleAction.List));
        var request = Assert.Single(roles.Requests);
        Assert.Equal(("powerbi://api.powerbi.com/v1.0/myorg/Dev", "Sales", 15), (request.DataSource, request.DatabaseName, request.ConnectTimeoutSeconds));
        Assert.Equal("secret-token", request.AccessToken);
        Assert.Contains("Sales (2222222) in Dev (1111111): Done.", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("\"roles\": [", scope.Out.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", scope.Out.Output + scope.Err.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ListPrintsPermissionsFiltersAndObjectSecurity()
    {
        using var scope = new ConsoleScope();
        var role = new RoleSpec(
            "Sales UK",
            "UK rows only",
            ModelAccess.Read,
            [
                new TablePermissionSpec("Region", "[Country] = \"UK\""),
                new TablePermissionSpec("Salary", MetadataPermission: MetadataAccess.None),
                new TablePermissionSpec("Employee", Columns: [new ColumnPermissionSpec("Email", MetadataAccess.None)]),
            ],
            [new MemberSpec("ann@contoso.com", "id-1", "AzureAD", "Auto")]);
        Assert.Equal(ExitCodes.Ok, Run(new FakeRoles((_, _) => new XmlaRolesResult(false, "Listed 1 role(s).", [role])), XmlaRoleAction.List));

        var json = scope.Out.Output[scope.Out.Output.IndexOf('{', StringComparison.Ordinal)..];
        var printed = Assert.Single(RoleJson.FromDocument(JsonNode.Parse(json)));
        Assert.Equal(role.Name, printed.Name);
        Assert.Equal(role.Tables, printed.Tables);
        Assert.Equal(role.Members, printed.Members);
        Assert.Contains("\"modelPermission\": \"Read\"", json, StringComparison.Ordinal);
        Assert.Contains("\"filterExpression\": \"[Country] = \\\"UK\\\"\"", json, StringComparison.Ordinal);
        Assert.True(
            json.IndexOf("\"members\"", StringComparison.Ordinal) < json.IndexOf("\"modelPermission\"", StringComparison.Ordinal),
            "existing keys keep their place; new keys come after");
    }

    [Theory]
    [InlineData(XmlaRoleAction.List)]
    [InlineData(XmlaRoleAction.MemberAdd)]
    [InlineData(XmlaRoleAction.MemberRemove)]
    public void EachCommandSendsItsChange(XmlaRoleAction action)
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        Assert.Equal(ExitCodes.Ok, Run(roles, action));
        RoleChange[] expected = action switch
        {
            XmlaRoleAction.MemberAdd => [new AddMember("Readers", "user@contoso.com")],
            XmlaRoleAction.MemberRemove => [new RemoveMember("Readers", "user@contoso.com")],
            _ => [],
        };
        Assert.Equal(expected, Assert.Single(roles.Requests).Changes);
    }

    [Fact]
    public void LocalEndpointDataSource()
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        Assert.Equal(ExitCodes.Ok, Run(roles, XmlaRoleAction.List, getEnv: Env((ServiceEndpoints.EndpointEnv, "http://127.0.0.1:5080"))));
        Assert.Equal($"http://127.0.0.1:5080/xmla/{WS}", roles.Requests[0].DataSource);
    }

    [Theory]
    [InlineData(XmlaRoleAction.List, "[dry-run] would list roles on semantic model \"Sales\" (2222222) in Dev (1111111)")]
    [InlineData(XmlaRoleAction.MemberAdd, "[dry-run] would add member \"user@contoso.com\" to role \"Readers\" on semantic model \"Sales\" (2222222) in Dev (1111111)")]
    [InlineData(XmlaRoleAction.MemberRemove, "[dry-run] would remove member \"user@contoso.com\" from role \"Readers\" on semantic model \"Sales\" (2222222) in Dev (1111111)")]
    public void DryRunNeverConnects(XmlaRoleAction action, string expected)
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        Assert.Equal(ExitCodes.Ok, Run(roles, action, dryRun: true, getEnv: Env((ReadOnlyGuard.ReadOnlyEnv, "1"))));
        Assert.Contains(expected, scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
    }

    [Fact]
    public void ReadOnlyBlocksChangesButNotList()
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        var env = Env((ReadOnlyGuard.ReadOnlyEnv, "1"));
        Assert.Equal(ExitCodes.User, Run(roles, XmlaRoleAction.MemberAdd, getEnv: env));
        Assert.Contains("Refusing semantic-model role member change", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
        Assert.Equal(ExitCodes.Ok, Run(roles, XmlaRoleAction.List, getEnv: env));
    }

    [Fact]
    public void ConfirmNamesEveryModelAndDeclineStops()
    {
        using var scope = new ConsoleScope("n\n");
        var roles = new FakeRoles();
        Assert.Equal(ExitCodes.User, Run(roles, XmlaRoleAction.MemberRemove, silent: false, target: WS + ":*"));
        Assert.Contains("About to remove semantic-model role member(s) via XMLA:", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("Remove: member \"user@contoso.com\" from role \"Readers\" on semantic model \"Sales\" (2222222) in Dev (1111111)", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("semantic model \"Stock\" (3333333)", scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
    }

    [Fact]
    public void FilterLimitsTheModels()
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        Assert.Equal(ExitCodes.Ok, Run(roles, XmlaRoleAction.MemberAdd, target: WS + ":*", filter: "sto"));
        Assert.Equal("Stock", Assert.Single(roles.Requests).DatabaseName);
    }

    [Fact]
    public void OneFailureKeepsGoingAndExitsTwo()
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles((request, _) => request.DatabaseName == "Sales"
            ? throw new XmlaRolesException("Role 'Readers' not found on model 'Sales'.", "role_not_found", "more")
            : new XmlaRolesResult(true, "Added.", []));
        Assert.Equal(ExitCodes.Api, Run(roles, XmlaRoleAction.MemberAdd, target: WS + ":*"));
        Assert.Equal(2, roles.Requests.Count);
        Assert.Contains(
            "Sales (2222222) in Dev (1111111): Role 'Readers' not found on model 'Sales'. (stage=connecting) [role_not_found] more",
            Unwrapped(scope),
            StringComparison.Ordinal);
        Assert.Contains("Stock (3333333) in Dev (1111111): Added.", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void CancelStopsRemainingModels()
    {
        using var scope = new ConsoleScope();
        using var cancel = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var roles = new FakeRoles((_, _) =>
        {
            cancel.Cancel();
            release.Wait(Long);
            return new XmlaRolesResult(true, "late", []);
        });
        Assert.Equal(ExitCodes.User, Run(roles, XmlaRoleAction.MemberAdd, target: WS + ":*", cancel: cancel.Token));
        release.Set();
        Assert.Single(roles.Requests);
        Assert.Contains("Aborted by user.", Unwrapped(scope), StringComparison.Ordinal);
    }

    [Fact]
    public void PreflightFailures()
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        Assert.Equal(ExitCodes.Api, Run(roles, XmlaRoleAction.List, Http(capacity: null)));
        Assert.Equal(ExitCodes.User, Run(roles, XmlaRoleAction.List, Http(type: "Report")));
        Assert.Equal(ExitCodes.User, Run(roles, XmlaRoleAction.List, Http(modelName: null)));
        Assert.Equal(ExitCodes.User, Run(roles, XmlaRoleAction.List, target: WS));
        Assert.Equal(ExitCodes.User, Run(roles, XmlaRoleAction.List, getToken: () => throw new AuthException("no sign-in")));
        var err = Unwrapped(scope);
        Assert.Contains("Workspace 'Dev' has no capacityId", err, StringComparison.Ordinal);
        Assert.Contains("Target 2222222 type is 'Report'; expected SemanticModel.", err, StringComparison.Ordinal);
        Assert.Contains("Semantic model 2222222 has no displayName for XMLA.", err, StringComparison.Ordinal);
        Assert.Contains("no sign-in", err, StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
    }

    private const string OnSales = "on semantic model \"Sales\" (2222222) in Dev (1111111)";

    /// <summary>Run <paramref name="request"/> on <c>Sales</c> (role <c>Sales</c> unless set); <paramref name="silent"/> / <paramref name="dryRun"/> override it.</summary>
    private static int Run(
        IXmlaRoleClient roles, SemanticModelRoleRequest request, Func<string, string?>? getEnv = null, bool? silent = null, bool? dryRun = null) =>
        SemanticModelRoleSync.RunSemanticModelRoleCommand(
            new SemanticModelRoleRequest
            {
                Action = request.Action,
                TargetValues = request.TargetValues ?? [WS + ":" + Sm],
                RoleName = request.RoleName ?? "Sales",
                NewName = request.NewName,
                Description = request.Description,
                Permission = request.Permission,
                Table = request.Table,
                Column = request.Column,
                Expression = request.Expression,
                Access = request.Access,
                Silent = silent ?? request.Silent,
                DryRun = dryRun ?? request.DryRun,
                GetEnv = getEnv ?? NoEnv,
            },
            roles,
            Http().Fabric,
            () => "secret-token");

    public static TheoryData<SemanticModelRoleRequest, RoleChange, string> RoleCommands => new()
    {
        {
            new() { Action = XmlaRoleAction.RoleCreate, Description = "UK", Permission = "readrefresh" },
            new CreateRole("Sales", "UK", ModelAccess.ReadRefresh),
            "create role \"Sales\" with ReadRefresh permission"
        },
        { new() { Action = XmlaRoleAction.RoleCreate }, new CreateRole("Sales"), "create role \"Sales\" with Read permission" },
        { new() { Action = XmlaRoleAction.RoleDelete }, new DeleteRole("Sales"), "delete role \"Sales\" with its members and permissions" },
        { new() { Action = XmlaRoleAction.RoleRename, NewName = "UK" }, new RenameRole("Sales", "UK"), "rename role \"Sales\" to \"UK\"" },
        { new() { Action = XmlaRoleAction.RoleSet, Description = "" }, new SetRoleProperties("Sales", ""), "set no description on role \"Sales\"" },
        {
            new() { Action = XmlaRoleAction.RoleSet, Description = "UK", Permission = "Administrator" },
            new SetRoleProperties("Sales", "UK", ModelAccess.Administrator),
            "set description \"UK\" and Administrator permission on role \"Sales\""
        },
        {
            new() { Action = XmlaRoleAction.FilterSet, Table = "Region", Expression = "[Country] = \"UK\"" },
            new SetTableFilter("Sales", "Region", "[Country] = \"UK\""),
            "set filter on table \"Region\" for role \"Sales\" to [Country] = \"UK\""
        },
        { new() { Action = XmlaRoleAction.FilterClear, Table = "Region" }, new ClearTableFilter("Sales", "Region"), "clear filter on table \"Region\" for role \"Sales\"" },
        {
            new() { Action = XmlaRoleAction.OlsSet, Table = "Employee", Column = "Email", Access = "NONE" },
            new SetColumnMetadata("Sales", "Employee", "Email", MetadataAccess.None),
            "set None access to column \"Employee\"[Email] for role \"Sales\""
        },
        {
            new() { Action = XmlaRoleAction.OlsSet, Table = "Salary", Access = "read" },
            new SetTableMetadata("Sales", "Salary", MetadataAccess.Read),
            "set Read access to table \"Salary\" for role \"Sales\""
        },
        {
            new() { Action = XmlaRoleAction.OlsClear, Table = "Salary" },
            new SetTableMetadata("Sales", "Salary", MetadataAccess.Default),
            "clear object-level security on table \"Salary\" for role \"Sales\""
        },
        {
            new() { Action = XmlaRoleAction.OlsClear, Table = "Employee", Column = "Email" },
            new SetColumnMetadata("Sales", "Employee", "Email", MetadataAccess.Default),
            "clear object-level security on column \"Employee\"[Email] for role \"Sales\""
        },
    };

    [Theory]
    [MemberData(nameof(RoleCommands))]
    public void RoleCommandsSendOneChange(SemanticModelRoleRequest request, RoleChange expected, string planned)
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        Assert.Equal(ExitCodes.Ok, Run(roles, request, silent: true));
        Assert.Equal([expected], Assert.Single(roles.Requests).Changes);

        Assert.Equal(ExitCodes.Ok, Run(roles, request, dryRun: true));
        Assert.Contains($"[dry-run] would {planned} {OnSales}", scope.Out.Output, StringComparison.Ordinal);
        Assert.Single(roles.Requests);
    }

    [Theory]
    [InlineData(XmlaRoleAction.RoleSet, null, null, null, "role set needs --description and/or --permission.")]
    [InlineData(XmlaRoleAction.RoleCreate, "Write", null, null, "--permission must be one of None, Read, ReadRefresh, Refresh, Administrator (got 'Write').")]
    [InlineData(XmlaRoleAction.OlsSet, null, "Region", "hidden", "--access must be none or read (got 'hidden').")]
    [InlineData(XmlaRoleAction.OlsSet, null, null, "none", "Missing option --table.")]
    [InlineData(XmlaRoleAction.FilterSet, null, "Region", null, "Missing option --expression.")]
    [InlineData(XmlaRoleAction.RoleRename, null, null, null, "Missing option --name / -n.")]
    public void BadRoleOptionsFailBeforeSignIn(XmlaRoleAction action, string? permission, string? table, string? access, string expected)
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        var tokens = 0;
        var code = SemanticModelRoleSync.RunSemanticModelRoleCommand(
            new SemanticModelRoleRequest { Action = action, TargetValues = [WS + ":" + Sm], RoleName = "Sales", Permission = permission, Table = table, Access = access, Silent = true, GetEnv = NoEnv },
            roles,
            () => throw new InvalidOperationException("no request expected"),
            () => $"{++tokens}");
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains(expected, Unwrapped(scope), StringComparison.Ordinal);
        Assert.Equal(0, tokens);
        Assert.Empty(roles.Requests);
    }

    [Fact]
    public void ConfirmListsEachChangeOnEachModel()
    {
        using var scope = new ConsoleScope("n\n");
        var roles = new FakeRoles();
        Assert.Equal(ExitCodes.User, Run(roles, new SemanticModelRoleRequest { Action = XmlaRoleAction.RoleDelete, TargetValues = [WS + ":*"] }));
        Assert.Contains("About to change semantic-model roles via XMLA:", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains($"Delete role \"Sales\" with its members and permissions {OnSales}", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("Delete role \"Sales\" with its members and permissions on semantic model \"Stock\" (3333333)", scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
    }

    [Fact]
    public void ReadOnlyBlocksRoleChanges()
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        var env = Env((ReadOnlyGuard.ReadOnlyEnv, "1"));
        Assert.Equal(ExitCodes.User, Run(roles, new SemanticModelRoleRequest { Action = XmlaRoleAction.RoleDelete, Silent = true }, env));
        Assert.Contains("Refusing semantic-model role change", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(roles.Requests);
        Assert.Equal(ExitCodes.Ok, Run(roles, new SemanticModelRoleRequest { Action = XmlaRoleAction.RoleDelete, DryRun = true }, env));
    }

    [Theory]
    [InlineData("create role \"Sales\" with Refresh permission", "create", "-r", "Sales", "--permission", "Refresh", "--description", "x")]
    [InlineData("rename role \"Sales\" to \"UK\"", "rename", "-r", "Sales", "-n", "UK")]
    [InlineData("set filter on table \"Region\" for role \"Sales\" to [Country] = \"UK\"", "filter", "set", "-r", "Sales", "--table", "Region", "--expression", "[Country] = \"UK\"")]
    [InlineData("set None access to column \"Employee\"[Email] for role \"Sales\"", "ols", "set", "-r", "Sales", "--table", "Employee", "--column", "Email", "--access", "none")]
    [InlineData("clear object-level security on table \"Salary\" for role \"Sales\"", "ols", "clear", "-r", "Sales", "--table", "Salary")]
    public void CommandLineReachesTheRoleRunner(string planned, params string[] args)
    {
        using var scope = new ConsoleScope();
        var roles = new FakeRoles();
        SemanticModelCommand.MakeClient = Http().Fabric;
        SemanticModelCommand.MakeRoleClient = () => roles;
        SemanticModelCommand.GetEnv = NoEnv;
        try
        {
            using var output = new StringWriter();
            Assert.Equal(ExitCodes.Ok, CliApp.Invoke(["semantic-model", "role", .. args, "-t", $"{WS}:{Sm}", "-d"], output, output, NoEnv));
            Assert.Contains($"[dry-run] would {planned} {OnSales}", scope.Out.Output, StringComparison.Ordinal);
            Assert.Empty(roles.Requests);
        }
        finally
        {
            SemanticModelCommand.MakeClient = null;
            SemanticModelCommand.MakeRoleClient = null;
            SemanticModelCommand.GetEnv = null;
        }
    }

    [Theory]
    [InlineData("Missing option --target / -t.", "list")]
    [InlineData("Missing option --role / -r.", "member", "add", "-t", "a", "extra")]
    [InlineData("Missing option --member.", "member", "add", "-t", "a", "-r", "b")]
    [InlineData("No such option: --nope", "member", "remove", "--nope")]
    [InlineData("Missing option --table.", "filter", "set", "-t", "a", "-r", "b", "--expression", "TRUE()")]
    [InlineData("Missing option --access.", "ols", "set", "-t", "a", "-r", "b", "--table", "T")]
    [InlineData("Missing option --name / -n.", "rename", "-t", "a", "-r", "b")]
    public void MissingOptionsReadLikeClick(string expected, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(CliApp.UsageErrorCode, CliApp.Invoke(["semantic-model", "role", .. args], output, error, NoEnv));
        Assert.Contains(expected, Echo.StripAnsi(error.ToString()), StringComparison.Ordinal);
        Assert.DoesNotContain("is required", error.ToString(), StringComparison.Ordinal);
    }
}
