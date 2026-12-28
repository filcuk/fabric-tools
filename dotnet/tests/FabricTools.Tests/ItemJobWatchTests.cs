using System.Text.Json.Nodes;
using FabricTools.Cli;
using FabricTools.Clients;
using FabricTools.Platform;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;

namespace FabricTools.Tests;

/// <summary><c>watch</c>: attach to runs already in progress.</summary>
[Collection(SerialConsoleTests.Name)]
public class ItemJobWatchTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string A = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string B = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string J1 = "00000000-0000-0000-0000-000000000001";
    private const string J2 = "00000000-0000-0000-0000-000000000002";
    private const string Start = "2026-03-01T08:00:00";

    /// <summary>Items A and B; job polls and refresh lists take the next scripted answer, repeating the last.</summary>
    private sealed class Service
    {
        public Service() => Http = new MockHttp(Handle);

        public MockHttp Http { get; }

        public string Type { get; init; } = "DataPipeline";

        public Dictionary<string, JsonObject[]> Runs { get; } = [];

        public Dictionary<string, Queue<JsonObject>> Polls { get; } = [];

        public Queue<JsonObject[]> Refreshes { get; } = [];

        public Func<SeenRequest, HttpResponseMessage?>? Intercept { get; set; }

        private HttpResponseMessage Handle(SeenRequest request)
        {
            if (Intercept?.Invoke(request) is { } custom)
            {
                return custom;
            }

            var path = request.Path;
            var id = path.Contains(B, StringComparison.Ordinal) ? B : A;
            if (path.EndsWith("/jobs/instances", StringComparison.Ordinal))
            {
                return List(Runs.GetValueOrDefault(id, []));
            }

            if (path.EndsWith("/refreshes", StringComparison.Ordinal))
            {
                return List(Refreshes.Count > 1 ? Refreshes.Dequeue() : Refreshes.Peek());
            }

            if (path.Contains("/jobs/instances/", StringComparison.Ordinal))
            {
                return Polls.TryGetValue(path[^36..], out var polls)
                    ? MockHttp.Respond(200, (polls.Count > 1 ? polls.Dequeue() : polls.Peek()).DeepClone())
                    : MockHttp.Respond(404, new JsonObject { ["message"] = "Gone" });
            }

            JsonObject Item(string item) => new() { ["id"] = item, ["displayName"] = item == A ? "Load Sales" : "Load Stock", ["type"] = Type };
            return path.EndsWith("/items", StringComparison.Ordinal) ? List([Item(A), Item(B)])
                : MockHttp.Respond(200, path.Contains("/items/", StringComparison.Ordinal) ? Item(id) : new JsonObject { ["displayName"] = "Dev" });
        }

        private static HttpResponseMessage List(JsonObject[] rows) =>
            MockHttp.Respond(200, new JsonObject { ["value"] = new JsonArray([.. rows.Select(row => row.DeepClone())]) });
    }

    private static JsonObject Job(string id, string status, string? error = null) => new()
    {
        ["id"] = id,
        ["status"] = status,
        ["startTimeUtc"] = Start,
        ["failureReason"] = error is null ? null : new JsonObject { ["message"] = error },
    };

    private static JsonObject Refresh(string id, string status, string? end = null) =>
        new() { ["requestId"] = id, ["status"] = status, ["startTime"] = Start, ["endTime"] = end };

    private static JsonObject ContentPart() => new()
    {
        ["path"] = "pipeline-content.json",
        ["payload"] = Convert.ToBase64String("""{"properties": {"activities": [{"name": "Copy1"}]}}"""u8),
        ["payloadType"] = "InlineBase64",
    };

    private static int Watch(
        Service service, string? job = null, string target = $"{WS}:{A}", ItemJobSpec? spec = null, Func<FabricClient>? makeClient = null, IDesktopNotifier? notifier = null, CancellationToken cancel = default)
    {
        var code = ItemJobWatch.RunWatchCommand(
            spec ?? ItemJobSpecs.PipelineRun with { Progress = null },
            new ItemJobSelection([target], null, null),
            job,
            notifier is not null,
            makeClient ?? service.Http.Fabric,
            service.Http.PowerBi,
            notifier,
            cancel);
        Assert.DoesNotContain(service.Http.Requests, r => r.Method == HttpMethod.Post && !r.Path.EndsWith("/queryactivityruns", StringComparison.Ordinal) && !r.Path.EndsWith("/getDefinition", StringComparison.Ordinal));
        return code;
    }

    private static string Errors(ConsoleScope scope) =>
        string.Join(' ', scope.Err.Output.Split([' ', '\r', '\n', '│'], StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void FollowsEveryActiveRun()
    {
        using var scope = new ConsoleScope();
        var service = new Service();
        service.Runs[A] = [Job(J1, "InProgress"), Job(B, "Completed")];
        service.Runs[B] = [Job(J2, "NotStarted")];
        service.Polls[J1] = new([Job(J1, "InProgress"), Job(J1, "Failed", "Copy1 failed")]);
        service.Polls[J2] = new([Job(J2, "Completed")]);
        Assert.Equal(ExitCodes.Api, Watch(service, target: $"{WS}:*"));
        Assert.Contains($"run failed Load Sales (aaaaaaa) in Dev (1111111) · job {J1}: Copy1 failed", Errors(scope), StringComparison.Ordinal);
        Assert.Contains($"run completed Load Stock (bbbbbbb) in Dev (1111111) · job {J2}", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("1 of 2 · pipeline: running (Load Sales)…", scope.Err.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingInProgressIsAWarning()
    {
        using var scope = new ConsoleScope();
        var service = new Service();
        service.Runs[A] = [Job(J1, "Completed")];
        Assert.Equal(ExitCodes.Ok, Watch(service));
        Assert.Contains("No run in progress for Load Sales (aaaaaaa) in Dev (1111111).", Errors(scope), StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Ok, Watch(service, target: $"{WS}:*"));
        Assert.Contains("No run in progress for any of the 2 targets.", Errors(scope), StringComparison.Ordinal);
    }

    [Fact]
    public void OneFailedLookupStillWatchesTheRest()
    {
        using var scope = new ConsoleScope();
        var service = new Service
        {
            Intercept = r => r.Path.EndsWith($"{A}/jobs/instances", StringComparison.Ordinal) ? MockHttp.Respond(403, new JsonObject { ["message"] = "No access" }) : null,
        };
        service.Runs[B] = [Job(J2, "InProgress")];
        service.Polls[J2] = new([Job(J2, "Completed")]);
        Assert.Equal(ExitCodes.Api, Watch(service, target: $"{WS}:*"));
        Assert.Contains("watch failed Load Sales (aaaaaaa) in Dev (1111111): No access", Errors(scope), StringComparison.Ordinal);
        Assert.Contains("run completed Load Stock", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void JobIdPicksOneRunEvenIfFinished()
    {
        using var scope = new ConsoleScope();
        var service = new Service();
        service.Polls[J1] = new([Job(J1, "Completed")]);
        service.Polls[J2] = new([Job(J2, "Failed", "Broken")]);
        Assert.Equal(ExitCodes.Ok, Watch(service, J1));
        Assert.Equal(ExitCodes.Api, Watch(service, J2));
        Assert.All(service.Http.Sleeps, seconds => Assert.Equal(0, seconds));
        Assert.Equal(ExitCodes.User, Watch(service, B));
        Assert.Contains($"No run {B} found for Load Sales", Errors(scope), StringComparison.Ordinal);
    }

    [Fact]
    public void JobIdNeedsAGuidAndOneTarget()
    {
        using var scope = new ConsoleScope();
        var service = new Service();
        Assert.Equal(ExitCodes.User, Watch(service, "../x"));
        Assert.Empty(service.Http.Requests);
        Assert.Equal(ExitCodes.User, Watch(service, J1, $"{WS}:*"));
        Assert.Contains("--job / -j needs exactly one target; got 2.", Errors(scope), StringComparison.Ordinal);
    }

    [Fact]
    public void InterruptNamesTheRun()
    {
        using var scope = new ConsoleScope();
        using var cancel = new CancellationTokenSource();
        var service = new Service();
        service.Runs[A] = [Job(J1, "InProgress")];
        service.Polls[J1] = new([Job(J1, "InProgress")]);
        service.Intercept = r =>
        {
            if (r.Path.Contains("/jobs/instances/", StringComparison.Ordinal))
            {
                cancel.CancelAfter(TimeSpan.FromMilliseconds(50));
            }

            return null;
        };
        Assert.Equal(ExitCodes.User, Watch(service, makeClient: () => new FabricClient(() => "tok", handler: service.Http), cancel: cancel.Token));
        Assert.Contains($"continues in the service: Load Sales (aaaaaaa) · job {J1}", Errors(scope), StringComparison.Ordinal);
    }

    [Fact]
    public void PipelineProgressCoversTheRunFromItsStart()
    {
        using var scope = new ConsoleScope();
        var service = new Service
        {
            Intercept = r => r.Path.EndsWith("/queryactivityruns", StringComparison.Ordinal)
                ? MockHttp.Respond(200, new JsonObject { ["value"] = new JsonArray(new JsonObject { ["activityName"] = "Copy1", ["status"] = "InProgress" }) })
                : r.Path.EndsWith("/getDefinition", StringComparison.Ordinal)
                    ? MockHttp.Respond(200, new JsonObject { ["definition"] = new JsonObject { ["parts"] = new JsonArray(ContentPart()) } })
                    : null,
        };
        service.Runs[A] = [Job(J1, "InProgress")];
        service.Polls[J1] = new([Job(J1, "InProgress"), Job(J1, "Completed")]);
        Assert.Equal(ExitCodes.Ok, Watch(service, spec: ItemJobSpecs.PipelineRun));
        var query = Assert.Single(service.Http.Requests, r => r.Path.EndsWith("/queryactivityruns", StringComparison.Ordinal));
        Assert.StartsWith("2026-03-01T07:55:00", query.Json.Str("lastUpdatedAfter"), StringComparison.Ordinal);
        Assert.Contains("pipeline: running (Load Sales) · 1/1 Copy1…", scope.Err.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SemanticModelWatchesTheActiveRefresh()
    {
        using var scope = new ConsoleScope();
        var service = new Service { Type = "SemanticModel" };
        service.Refreshes.Enqueue([Refresh(J1, "Unknown")]);
        service.Refreshes.Enqueue([Refresh(J1, "Unknown")]);
        service.Refreshes.Enqueue([Refresh(J1, "Completed", Start)]);
        Assert.Equal(ExitCodes.Ok, Watch(service, spec: ItemJobSpecs.SemanticModelRefresh));
        Assert.Contains($"refresh completed Load Sales (aaaaaaa) in Dev (1111111) · job {J1}", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SemanticModelJobId()
    {
        using var scope = new ConsoleScope();
        Service Model(params JsonObject[][] lists)
        {
            var service = new Service { Type = "SemanticModel" };
            Array.ForEach(lists, service.Refreshes.Enqueue);
            return service;
        }

        int Run(Service service) => Watch(service, J1, spec: ItemJobSpecs.SemanticModelRefresh);

        // Just started: not listed at first.
        Assert.Equal(ExitCodes.Ok, Run(Model([], [Refresh(J1, "Unknown")], [Refresh(J1, "Completed", Start)])));

        // Finished runs are judged from the entry found, without polling the short list.
        var finished = Model([Refresh(J1, "Completed", Start)]);
        Assert.Equal(ExitCodes.Ok, Run(finished));
        Assert.Single(finished.Http.Requests, r => r.Path.EndsWith("/refreshes", StringComparison.Ordinal));
        Assert.Equal(ExitCodes.Api, Run(Model([Refresh(J1, "Failed", Start)])));
        Assert.Equal(ExitCodes.Api, Run(Model([Refresh(J1, "Unknown", Start)])));

        var unknown = Model([Refresh(J2, "Completed", Start)]);
        Assert.Equal(ExitCodes.User, Run(unknown));
        Assert.Equal(3, unknown.Http.Requests.Count(r => r.Path.EndsWith("/refreshes", StringComparison.Ordinal)));
        Assert.Contains($"No refresh {J1} found", Errors(scope), StringComparison.Ordinal);
    }

    private sealed class Notifier(Func<bool>? show = null) : IDesktopNotifier
    {
        public List<(string Title, string Body, bool Failed)> Shown { get; } = [];

        public bool Show(string title, string body, bool failed, CancellationToken cancel = default)
        {
            Shown.Add((title, body, failed));
            return show?.Invoke() ?? true;
        }
    }

    [Fact]
    public void NotifiesOnceWithTheResult()
    {
        using var scope = new ConsoleScope();
        var service = new Service();
        service.Runs[A] = [Job(J1, "InProgress")];
        service.Polls[J1] = new([Job(J1, "Completed")]);
        var one = new Notifier();
        Assert.Equal(ExitCodes.Ok, Watch(service, notifier: one));
        Assert.Equal([("Run completed", "Load Sales (aaaaaaa) in Dev (1111111)", false)], one.Shown);

        service.Runs[B] = [Job(J2, "InProgress")];
        service.Polls[J2] = new([Job(J2, "Failed", "Broken")]);
        var several = new Notifier();
        Assert.Equal(ExitCodes.Api, Watch(service, target: $"{WS}:*", notifier: several));
        Assert.Equal([("Runs: 1 completed, 1 failed", "Load Stock (bbbbbbb) in Dev (1111111)", true)], several.Shown);

        var none = new Notifier();
        service.Runs.Clear();
        Assert.Equal(ExitCodes.Ok, Watch(service, notifier: none));
        Assert.Empty(none.Shown);
    }

    [Fact]
    public void LostContactAndSignInAreNotified()
    {
        using var scope = new ConsoleScope();
        foreach (var error in new Exception[] { new HttpRequestException("Reset."), new FabricTools.Auth.AuthException("Sign in again.") })
        {
            var service = new Service { Intercept = r => r.Path.Contains("/jobs/instances/", StringComparison.Ordinal) ? throw error : null };
            service.Runs[A] = [Job(J1, "InProgress")];
            var notifier = new Notifier();
            Assert.NotEqual(ExitCodes.Ok, Watch(service, notifier: notifier));
            Assert.Equal([("Run status unknown", "Load Sales (aaaaaaa) in Dev (1111111)", true)], notifier.Shown);
        }
    }

    [Fact]
    public void ABrokenNotifierNeverChangesTheResult()
    {
        using var scope = new ConsoleScope();
        var service = new Service();
        service.Polls[J1] = new([Job(J1, "Completed")]);
        Assert.Equal(ExitCodes.Ok, Watch(service, J1, notifier: new Notifier(() => false)));
        Assert.Equal(ExitCodes.Ok, Watch(service, J1, notifier: new Notifier(() => throw new InvalidOperationException())));
        Assert.Contains("Could not show a desktop notification.", scope.Err.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshNotifiesOnlyWhenAskedAndNeverWithNoWait()
    {
        using var scope = new ConsoleScope();
        var service = new Service { Type = "SemanticModel" };
        service.Intercept = r => r.Method == HttpMethod.Post ? MockHttp.Respond(202, null, ("x-ms-request-id", J1)) : null;
        service.Refreshes.Enqueue([Refresh(J1, "Completed", Start)]);
        var notifier = new Notifier();
        int Run(bool notify, bool noWait) => ItemJobRunner.RunItemJobCommand(
            ItemJobSpecs.SemanticModelRefresh,
            new ItemJobRequest { TargetValues = [$"{WS}:{A}"], Silent = true, Notify = notify, NoWait = noWait, GetEnv = _ => null },
            service.Http.Fabric,
            service.Http.PowerBi,
            notifier);
        Assert.Equal(ExitCodes.Ok, Run(notify: false, noWait: false));
        Assert.Empty(notifier.Shown);
        Assert.Equal(ExitCodes.Ok, Run(notify: true, noWait: false));
        Assert.Equal(("Refresh completed", "Load Sales (aaaaaaa) in Dev (1111111)", false), Assert.Single(notifier.Shown));

        service.Http.Requests.Clear();
        Assert.Equal(ExitCodes.User, Run(notify: true, noWait: true));
        Assert.Empty(service.Http.Requests);
        Assert.Contains("--notify needs to wait", Errors(scope), StringComparison.Ordinal);
    }

    [Fact]
    public void LongNotificationTextIsCut()
    {
        var buffer = new char[5];
        WindowsDesktopNotifier.Copy("abcdefgh", buffer);
        Assert.Equal("abc…\0", new string(buffer));
        WindowsDesktopNotifier.Copy("ab", buffer);
        Assert.Equal("ab\0\0\0", new string(buffer));
    }

    [Fact]
    public void NoWaitPrintsTheWatchCommand()
    {
        using var scope = new ConsoleScope();
        var service = new Service
        {
            Intercept = r => r.Method == HttpMethod.Post ? MockHttp.Respond(202, null, ("Location", $"https://x/v1/workspaces/w/items/i/jobs/instances/{J1}")) : null,
        };
        int Start(string target) => ItemJobRunner.RunItemJobCommand(
            ItemJobSpecs.PipelineRun, new ItemJobRequest { TargetValues = [target], Silent = true, NoWait = true, GetEnv = _ => null }, service.Http.Fabric);
        Assert.Equal(ExitCodes.Ok, Start($"{WS}:{A}"));
        Assert.Contains($"Follow it with: fabric-tools pipeline watch -t {WS}:{A} -j {J1}", scope.Err.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Ok, Start($"{WS}:*"));
        Assert.Contains("Follow them with fabric-tools pipeline watch and the same targets.", scope.Err.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("notebook")]
    [InlineData("pipeline")]
    [InlineData("dataflow")]
    [InlineData("semantic-model")]
    public void HelpListsFlags(string group)
    {
        using var output = new StringWriter();
        Assert.Equal(ExitCodes.Ok, CliApp.Invoke([group, "watch", "--help"], output, output, _ => null));
        var text = Echo.StripAnsi(output.ToString());
        Assert.All(["--target", "--manifest", "--filter", "--job", "-j", "--notify"], flag => Assert.Contains(flag, text, StringComparison.Ordinal));
        Assert.DoesNotContain("--silent", text, StringComparison.Ordinal);
    }
}
