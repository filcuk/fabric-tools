using System.Text.Json.Nodes;
using FabricTools.Cli;
using FabricTools.Cli.Commands;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;

namespace FabricTools.Tests;

/// <summary><c>status</c> and <c>history</c> of runs / refreshes.</summary>
[Collection(SerialConsoleTests.Name)]
public class ItemJobHistoryTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string A = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string B = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Two items in one workspace; <paramref name="runs"/> answers the run list of an item (page token or null).</summary>
    private static MockHttp Service(string type, Func<string, string?, HttpResponseMessage> runs) => new(request =>
    {
        var path = request.Path;
        var id = path.Contains(B, StringComparison.Ordinal) ? B : A;
        if (path.EndsWith("/jobs/instances", StringComparison.Ordinal) || path.EndsWith("/refreshes", StringComparison.Ordinal))
        {
            return runs(id, request.Query("continuationToken"));
        }

        JsonObject Item(string item) => new() { ["id"] = item, ["displayName"] = item == A ? "Load Sales" : "Load Stock", ["type"] = type };
        return MockHttp.Respond(200, path.EndsWith("/items", StringComparison.Ordinal)
            ? new JsonObject { ["value"] = new JsonArray(Item(A), Item(B)) }
            : path.Contains("/items/", StringComparison.Ordinal) ? Item(id) : new JsonObject { ["displayName"] = "Dev" });
    });

    private static JsonObject Job(string id, string status, string? start, string? end = null, string? error = null) => new()
    {
        ["id"] = id,
        ["jobType"] = "Pipeline",
        ["invokeType"] = "Scheduled",
        ["status"] = status,
        ["startTimeUtc"] = start,
        ["endTimeUtc"] = end,
        ["failureReason"] = error is null ? null : new JsonObject { ["errorCode"] = "E", ["message"] = error },
    };

    private static HttpResponseMessage Page(params JsonObject[] rows) => MockHttp.Respond(200, new JsonObject { ["value"] = new JsonArray([.. rows]) });

    private static ItemJobSelection Select(string target, string? filter = null) => new([target], null, filter);

    private static int History(MockHttp http, string target = $"{WS}:{A}", int limit = 10) =>
        ItemJobHistory.RunHistoryCommand(ItemJobSpecs.PipelineRun, Select(target), limit, http.Fabric, http.PowerBi, () => Now);

    private static string[][] Table(ConsoleScope scope) =>
        [.. Echo.StripAnsi(scope.Out.Output).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd().Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))];

    private static string Errors(ConsoleScope scope) =>
        string.Join(' ', scope.Err.Output.Split([' ', '\r', '\n', '│'], StringSplitOptions.RemoveEmptyEntries));

    private static string Local(int hour) =>
        new DateTimeOffset(2026, 3, 1, hour, 0, 0, TimeSpan.Zero).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void HistorySortsAllPagesNewestFirst()
    {
        using var scope = new ConsoleScope();
        var http = Service("DataPipeline", (_, token) => token is null
            ? MockHttp.Respond(200, new JsonObject
            {
                ["value"] = new JsonArray(
                    Job("j1", "Completed", "2026-03-01T08:00:00.1234567", "2026-03-01T09:01:02.1234567"),
                    Job("j3", "InProgress", "2026-03-01T11:00:00Z", "0001-01-01T00:00:00")),
                ["continuationToken"] = "next",
            })
            : Page(Job("j2", "Failed", "2026-03-01T10:00:00", "2026-03-01T10:00:05", "Copy1 failed\r\n[red]twice")));
        Assert.Equal(ExitCodes.Ok, History(http));
        Assert.Equal(
            [
                ["NAME", "STATUS", "TYPE", "TRIGGER", "STARTED", "DURATION", "JOB", "ERROR"],
                ["Load Sales", "InProgress", "Pipeline", "Scheduled", Local(11), "1:00:00", "j3", "-"],
                ["Load Sales", "Failed", "Pipeline", "Scheduled", Local(10), "0:00:05", "j2", "Copy1 failed [red]twice"],
                ["Load Sales", "Completed", "Pipeline", "Scheduled", Local(8), "1:01:02", "j1", "-"],
            ],
            Table(scope));
    }

    [Fact]
    public void LimitCountsPerItemAndMustBePositive()
    {
        using var scope = new ConsoleScope();
        var http = Service("DataPipeline", (id, _) => Page(
            Job(id[..1] + "1", "Completed", "2026-03-01T08:00:00", "2026-03-01T08:00:01"),
            Job(id[..1] + "2", "Completed", "2026-03-01T09:00:00", "2026-03-01T09:00:01"),
            Job(id[..1] + "3", "NotStarted", null)));
        Assert.Equal(ExitCodes.Ok, History(http, $"{WS}:*", limit: 2));
        Assert.Equal(["a3", "a2", "b3", "b2"], Table(scope).Skip(1).Select(row => row[6]));

        http.Requests.Clear();
        Assert.Equal(ExitCodes.User, History(http, limit: 0));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public void StatusShowsTheLatestRunOfEachItem()
    {
        using var scope = new ConsoleScope();
        var http = Service("DataPipeline", (id, _) => id == B
            ? Page()
            : Page(
                Job("old", "Failed", "2026-03-01T08:00:00", "2026-03-01T08:00:01", "Broken"),
                Job("new", "Completed", "2026-03-01T09:00:00", "2026-03-01T09:00:01")));
        Assert.Equal(ExitCodes.Ok, ItemJobHistory.RunStatusCommand(ItemJobSpecs.PipelineRun, Select($"{WS}:*"), http.Fabric, http.PowerBi, () => Now));
        Assert.Equal(
            [
                ["NAME", "STATUS", "TYPE", "TRIGGER", "STARTED", "DURATION", "JOB", "TARGET"],
                ["Load Sales", "Completed", "Pipeline", "Scheduled", Local(9), "0:00:01", "new", $"{WS}:{A}"],
                ["Load Stock", "never run", "-", "-", "-", "-", "-", $"{WS}:{B}"],
            ],
            Table(scope));
        Assert.All(http.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public void OneFailedLookupKeepsTheRest()
    {
        using var scope = new ConsoleScope();
        var http = Service("DataPipeline", (id, _) => id == A
            ? MockHttp.Respond(403, new JsonObject { ["message"] = "No access" })
            : Page(Job("j1", "Completed", "2026-03-01T08:00:00", "2026-03-01T08:00:01")));
        Assert.Equal(ExitCodes.Api, History(http, $"{WS}:*"));
        Assert.Equal("Load Stock", Table(scope)[1][0]);
        Assert.Contains("history failed Load Sales (aaaaaaa) in Dev (1111111): No access", Errors(scope), StringComparison.Ordinal);
    }

    [Fact]
    public void SemanticModelUsesRefreshHistory()
    {
        using var scope = new ConsoleScope();
        var http = Service("SemanticModel", (_, _) => Page(
            new JsonObject { ["requestId"] = "r1", ["status"] = "Unknown", ["refreshType"] = "Scheduled", ["startTime"] = "2026-03-01T11:59:00Z" },
            new JsonObject
            {
                ["requestId"] = "r0",
                ["status"] = "Failed",
                ["refreshType"] = "ViaApi",
                ["startTime"] = "2026-03-01T10:00:00Z",
                ["endTime"] = "2026-03-01T10:00:30Z",
                ["serviceExceptionJson"] = """{"errorCode":"ModelRefresh_ShortMessage"}""",
            }));
        int Run(int limit) => ItemJobHistory.RunHistoryCommand(
            ItemJobSpecs.SemanticModelRefresh, Select($"{WS}:{A}"), limit, http.Fabric, http.PowerBi, () => Now);
        Assert.Equal(ExitCodes.Ok, Run(10));
        Assert.Equal(["Load Sales", "InProgress", "Refresh", "Scheduled", Local(11).Replace(":00:00", ":59:00", StringComparison.Ordinal), "0:01:00", "r1", "-"], Table(scope)[1]);
        Assert.Equal("ModelRefresh_ShortMessage", Table(scope)[2][7]);
        Assert.Equal(ExitCodes.Ok, Run(200));
        Assert.Equal([null, "200"], http.Requests.Where(r => r.Path.EndsWith("/refreshes", StringComparison.Ordinal)).Select(r => r.Query("$top")));
    }

    [Fact]
    public void WrongTypeAndMissingTargetsFail()
    {
        using var scope = new ConsoleScope();
        var http = Service("Notebook", (_, _) => Page());
        Assert.Equal(ExitCodes.User, History(http));
        Assert.Equal(ExitCodes.User, History(http, WS));
        Assert.Equal(ExitCodes.User, ItemJobHistory.RunStatusCommand(ItemJobSpecs.PipelineRun, new ItemJobSelection(null, null, null), http.Fabric));
        Assert.Contains("type is 'Notebook'; expected DataPipeline.", Errors(scope), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("notebook")]
    [InlineData("pipeline")]
    [InlineData("dataflow")]
    [InlineData("semantic-model")]
    public void HelpListsFlags(string group)
    {
        foreach (var command in new[] { "status", "history" })
        {
            using var output = new StringWriter();
            Assert.Equal(ExitCodes.Ok, CliApp.Invoke([group, command, "--help"], output, output, _ => null));
            var text = Echo.StripAnsi(output.ToString());
            Assert.All(["--target", "--manifest", "--filter"], flag => Assert.Contains(flag, text, StringComparison.Ordinal));
            Assert.Equal(command == "history", text.Contains("--limit", StringComparison.Ordinal));
            Assert.All(["--silent", "--dry-run", "--no-wait"], flag => Assert.DoesNotContain(flag, text, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void LimitMustBeANumber()
    {
        using var output = new StringWriter();
        Assert.Equal(CliApp.UsageErrorCode, CliApp.Invoke(["pipeline", "history", "-t", WS, "-l", "abc"], output, output, _ => null));
        Assert.Contains("must be a whole number", Echo.StripAnsi(output.ToString()), StringComparison.Ordinal);
    }

    [Fact]
    public void CommandLineReachesTheRunnerUnderReadOnly()
    {
        using var scope = new ConsoleScope();
        var http = Service("DataPipeline", (_, _) => Page(
            Job("j1", "Completed", "2026-03-01T08:00:00", "2026-03-01T08:00:01"), Job("j2", "Completed", "2026-03-01T09:00:00", "2026-03-01T09:00:01")));
        PipelineCommand.MakeClient = http.Fabric;
        PipelineCommand.GetEnv = name => name == ReadOnlyGuard.ReadOnlyEnv ? "1" : null;
        try
        {
            using var output = new StringWriter();
            Assert.Equal(ExitCodes.Ok, CliApp.Invoke(["pipeline", "history", "-t", $"{WS}:{A}", "-l", "1"], output, output, _ => null));
            Assert.Equal("j2", Assert.Single(Table(scope).Skip(1))[6]);
        }
        finally
        {
            PipelineCommand.MakeClient = null;
            PipelineCommand.GetEnv = null;
        }
    }
}
