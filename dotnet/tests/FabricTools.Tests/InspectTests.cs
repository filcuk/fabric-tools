using System.Text.Json.Nodes;
using FabricTools.Cli;
using FabricTools.Clients;
using FabricTools.Inspect;
using FabricTools.Ui;

namespace FabricTools.Tests;

/// <summary>Ports test_inspect_cmd.py, plus the runner and help.</summary>
[Collection(SerialConsoleTests.Name)]
public class InspectTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Item = "22222222-2222-2222-2222-222222222222";

    private static JsonObject Row(string name, string type, string id = Item) =>
        new() { ["displayName"] = name, ["id"] = id, ["type"] = type };

    private static MockHttp Service(params JsonObject[] rows) => new(request =>
        request.Path.EndsWith("/workspaces", StringComparison.Ordinal) || request.Path.EndsWith("/items", StringComparison.Ordinal)
            ? MockHttp.Respond(200, new JsonObject { ["value"] = new JsonArray([.. rows.Select(r => r.DeepClone())]) })
            : MockHttp.Respond(200, rows[0].DeepClone()));

    private static string[] Lines(ConsoleScope scope) =>
        [.. Echo.StripAnsi(scope.Out.Output).TrimEnd('\n').Split('\n').Select(l => l.TrimEnd())];

    [Fact]
    public void FilterByNameThenType()
    {
        JsonObject[] rows = [Row("Sales ETL", "Notebook"), Row("Marketing", "Notebook"), Row("sales archive", "Report")];
        Assert.Equal([rows[0], rows[2]], InspectRunner.Filter(rows, "SALES", null));
        Assert.Equal(rows, InspectRunner.Filter(rows, "", null));
        Assert.Equal([rows[0]], InspectRunner.Filter(rows, "sales", "Notebook"));
        Assert.Empty(InspectRunner.Filter(rows, null, "notebook"));
    }

    [Fact]
    public void WorkspaceTableAlignsAndMarksMissing()
    {
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, InspectRunner.ListWorkspaces(null, null, Service(Row("Mine [x]", "Personal", WS)).Fabric));
        var lines = Lines(scope);
        Assert.Equal(["NAME", "ID", "TYPE", "CAPACITY", "DOMAIN"], lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal($"Mine [x]  {WS}  Personal  -         -", lines[1]);
    }

    [Fact]
    public void LongRowsAreNotWrapped()
    {
        using var scope = new ConsoleScope();
        scope.Out.Profile.Width = 60;
        Assert.Equal(ExitCodes.Ok, InspectRunner.ListItems(WS, null, null, Service(Row("ETL", "Notebook"), Row("Longer name", "Report")).Fabric));
        var lines = Lines(scope);
        Assert.Equal(3, lines.Length);
        var column = lines[0].IndexOf("TARGET", StringComparison.Ordinal);
        Assert.All(lines[1..], line => Assert.StartsWith($"{WS}:{Item}  ", line[column..], StringComparison.Ordinal));
    }

    [Fact]
    public void ItemListPassesTypeToTheService()
    {
        using var scope = new ConsoleScope();
        var http = Service(Row("ETL", "Notebook"));
        Assert.Equal(ExitCodes.Ok, InspectRunner.ListItems(WS, "zzz", "Notebook", http.Fabric));
        Assert.Equal("Notebook", http.Requests.Single().Query("type"));
        Assert.Equal(["No items matched."], Lines(scope));
    }

    [Fact]
    public void DetailSkipsEmptyFields()
    {
        using var scope = new ConsoleScope();
        var row = Row("Finance", "Workspace", WS);
        row["description"] = "";
        row["capacityId"] = null;
        Assert.Equal(ExitCodes.Ok, InspectRunner.GetWorkspace(WS, Service(row).Fabric));
        Assert.Equal([$"         id  {WS}", "displayName  Finance", "       type  Workspace"], Lines(scope));
    }

    [Fact]
    public void ItemDetail()
    {
        using var scope = new ConsoleScope();
        var row = Row("ETL", "Notebook");
        row["workspaceId"] = WS;
        Assert.Equal(ExitCodes.Ok, InspectRunner.GetItem($"{WS}:{Item}", Service(row).Fabric));
        Assert.Equal([$"         id  {Item}", "displayName  ETL", "       type  Notebook", $"workspaceId  {WS}"], Lines(scope));
    }

    [Fact]
    public void TargetShapes()
    {
        Assert.Equal(WS, InspectRunner.WorkspaceTarget(WS, "workspace get").WorkspaceId);
        Assert.Equal(Item, InspectRunner.ItemTarget($"{WS}:{Item}").ItemId);
        string Error(Action action) => Assert.Throws<InspectException>(action).Message;
        Assert.Contains("workspace get", Error(() => InspectRunner.WorkspaceTarget($"{WS}:{Item}", "workspace get")), StringComparison.Ordinal);
        Assert.Contains("item list", Error(() => InspectRunner.WorkspaceTarget($"{WS}:{Item}", "item list")), StringComparison.Ordinal);
        Assert.Contains("item get", Error(() => InspectRunner.ItemTarget(WS)), StringComparison.Ordinal);
        Assert.Contains("invalid workspace id: 'not-a-guid'", Error(() => InspectRunner.WorkspaceTarget("not-a-guid", "workspace get")), StringComparison.Ordinal);
        Assert.Contains("single workspace", Error(() => InspectRunner.WorkspaceTarget($"{WS},{WS}", "workspace get")), StringComparison.Ordinal);
        Assert.Contains("single workspace", Error(() => InspectRunner.WorkspaceTarget(" ", "workspace get")), StringComparison.Ordinal);
    }

    [Fact]
    public void BadTargetFailsBeforeSignIn()
    {
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.User, InspectRunner.GetItem(WS, () => throw new InvalidOperationException("must not connect")));
        Assert.Contains("inspect item get requires --target", scope.Err.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ServiceAndNetworkErrorsExitTwo()
    {
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Api, InspectRunner.GetWorkspace(WS, new MockHttp(_ => MockHttp.Respond(404)).Fabric));
        Assert.Equal(ExitCodes.Api, InspectRunner.ListWorkspaces(null, null, new MockHttp(_ => throw new HttpRequestException("no route")).Fabric));
        Assert.Contains("no route", scope.Err.Output, StringComparison.Ordinal);
    }
}
