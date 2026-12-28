using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Cli;
using FabricTools.Clients;
using FabricTools.Kinds.Pipeline;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;

namespace FabricTools.Tests;

/// <summary>Run / refresh runner, pipeline progress and CLI wiring (ports test_item_job*.py and test_pipeline_progress.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class ItemJobTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string A = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string B = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string One = WS + ":" + A;
    private const string All = WS + ":*";

    private const string Content = """
        {"properties": {"activities": [
          {"name": "Wait1", "type": "Wait"},
          {"name": "ForEachTable", "type": "ForEach", "typeProperties": {"activities": [{"name": "CopyTable"}]}},
          {"name": "Notify", "type": "WebActivity"}, {"name": "Wait1", "type": "Wait"}, {"type": "Wait"}]}}
        """;

    /// <summary>Fabric + Power BI service with two items; <see cref="Statuses"/> scripts the polls of each item's job.</summary>
    private sealed class Fake
    {
        public Fake() => Http = new MockHttp(Handle);

        public MockHttp Http { get; }

        public string Type { get; set; } = "DataPipeline";

        /// <summary><c>pipeline-content.json</c> served by <c>getDefinition</c>.</summary>
        public string Definition { get; set; } = Content;

        public Dictionary<string, Queue<string>> Statuses { get; } = [];

        public Func<SeenRequest, HttpResponseMessage?>? Intercept { get; set; }

        public IEnumerable<string> Started => Http.Requests
            .Where(r => r.Method == HttpMethod.Post && (r.Path.EndsWith("/instances", StringComparison.Ordinal) || r.Path.EndsWith("/refreshes", StringComparison.Ordinal)))
            .Select(r => r.Path);

        public IEnumerable<SeenRequest> Polls => Http.Requests.Where(r => r.Path.Contains("/jobs/instances/", StringComparison.Ordinal));

        private HttpResponseMessage Handle(SeenRequest request)
        {
            if (Intercept?.Invoke(request) is { } custom)
            {
                return custom;
            }

            var path = request.Path;
            var id = path.Contains(B, StringComparison.Ordinal) ? B : A;
            if (path.EndsWith("/queryactivityruns", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["value"] = new JsonArray(Run("Wait1", "InProgress", "1")) });
            }

            if (path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject
                {
                    ["definition"] = new JsonObject
                    {
                        ["parts"] = new JsonArray(new JsonObject
                        {
                            ["path"] = "pipeline-content.json",
                            ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Definition)),
                            ["payloadType"] = "InlineBase64",
                        }),
                    },
                });
            }

            if (path.EndsWith("/refreshes", StringComparison.Ordinal))
            {
                return request.Method == HttpMethod.Post
                    ? MockHttp.Respond(202, null, ("Location", "https://x/groups/g/datasets/d/refreshes/rf-1"), ("x-ms-request-id", "req-1"))
                    : MockHttp.Respond(200, new JsonObject { ["value"] = new JsonArray(new JsonObject { ["requestId"] = "rf-1", ["status"] = "Completed" }) });
            }

            if (request.Method == HttpMethod.Post)
            {
                return MockHttp.Respond(202, null, ("Location", $"https://x/v1/workspaces/w/items/i/jobs/instances/job-{id[..4]}"), ("Retry-After", "1"));
            }

            if (path.Contains("/jobs/instances/", StringComparison.Ordinal))
            {
                var status = Statuses.TryGetValue(id, out var queue) && queue.Count > 0 ? queue.Dequeue() : "Completed";
                var body = new JsonObject { ["status"] = status };
                if (status == "Failed")
                {
                    body["failureReason"] = new JsonObject { ["errorCode"] = "ActivityFailed", ["message"] = "Copy1 failed" };
                }

                return MockHttp.Respond(200, body);
            }

            if (path.EndsWith("/items", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["value"] = new JsonArray(Item(A), Item(B)) });
            }

            return MockHttp.Respond(200, path.Contains("/items/", StringComparison.Ordinal) ? Item(id) : new JsonObject { ["displayName"] = "Dev" });
        }

        private JsonObject Item(string id) => new() { ["id"] = id, ["displayName"] = id == A ? "Load Sales" : "Load Stock", ["type"] = Type };
    }

    private static JsonObject Run(string name, string status, string start) =>
        new() { ["activityName"] = name, ["status"] = status, ["activityRunStart"] = start };

    private static int Run(
        Fake fake,
        ItemJobSpec? spec = null,
        string? target = One,
        string? filter = null,
        bool silent = true,
        bool dryRun = false,
        bool noWait = false,
        bool readOnly = false,
        IReadOnlyList<string>? parameters = null,
        string? manifest = null,
        Func<FabricClient>? makeClient = null,
        CancellationToken cancel = default) =>
        ItemJobRunner.RunItemJobCommand(
            spec ?? ItemJobSpecs.NotebookRun with { Kind = "pipeline", Noun = "pipeline", Label = "pipeline", JobType = "Pipeline" },
            new ItemJobRequest
            {
                TargetValues = target is null ? null : [target],
                NameFilter = filter,
                Silent = silent,
                DryRun = dryRun,
                NoWait = noWait,
                Parameters = parameters,
                Manifest = manifest,
                GetEnv = name => readOnly && name == ReadOnlyGuard.ReadOnlyEnv ? "1" : null,
            },
            makeClient ?? fake.Http.Fabric,
            fake.Http.PowerBi,
            cancel: cancel);

    private static string Unwrapped(ConsoleScope scope) =>
        string.Join(' ', scope.Err.Output.Split([' ', '\r', '\n', '│'], StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void DryRunNeverStarts()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake();
        Assert.Equal(ExitCodes.Ok, Run(fake, dryRun: true, readOnly: true));
        Assert.Contains("[dry-run] would run pipeline Load Sales (aaaaaaa) in Dev (1111111)", scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(fake.Started);
    }

    [Fact]
    public void ReadOnlyAndMissingTargetsStopBeforeAnyRequest()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake();
        Assert.Equal(ExitCodes.User, Run(fake, readOnly: true));
        Assert.Equal(ExitCodes.User, Run(fake, target: null));
        Assert.Equal(ExitCodes.User, Run(fake, filter: "x"));
        Assert.Contains("Refusing pipeline run", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Contains("Provide --target / -t", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(fake.Http.Requests);
    }

    [Fact]
    public void WrongTypeAndWorkspaceOnlyTargets()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Type = "Notebook" };
        Assert.Equal(ExitCodes.User, Run(fake));
        Assert.Equal(ExitCodes.User, Run(fake, target: WS));
        Assert.Contains("type is 'Notebook'; expected DataPipeline.", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(fake.Started);
    }

    [Fact]
    public void WaitsByDefault()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake();
        fake.Statuses[A] = new(["InProgress", "Completed"]);
        Assert.Equal(ExitCodes.Ok, Run(fake));
        Assert.Contains("Waiting for each pipeline run to finish. Skip waiting with --no-wait / -w.", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Contains("run completed Load Sales (aaaaaaa) in Dev (1111111)", scope.Out.Output, StringComparison.Ordinal);
        Assert.EndsWith($"/items/{A}/jobs/Pipeline/instances", Assert.Single(fake.Started), StringComparison.Ordinal);
        Assert.Equal(2, fake.Polls.Count());
    }

    [Fact]
    public void NoWaitPrintsTheJobId()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake();
        Assert.Equal(ExitCodes.Ok, Run(fake, noWait: true));
        Assert.Contains("run started Load Sales (aaaaaaa) in Dev (1111111) · job job-aaaa", scope.Out.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Skip waiting", scope.Err.Output, StringComparison.Ordinal);
        Assert.Empty(fake.Polls);
    }

    [Fact]
    public void FailuresDoNotStopTheRest()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake();
        fake.Statuses[A] = new(["Failed"]);
        Assert.Equal(ExitCodes.Api, Run(fake, target: All, filter: "load"));
        Assert.Contains("run failed Load Sales (aaaaaaa) in Dev (1111111): Copy1 failed", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Contains("run completed Load Stock (bbbbbbb) in Dev (1111111)", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("2 of 2 · pipeline: running (Load Stock)…", scope.Err.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void NetworkTroubleWhileWaitingIsNotCalledAFailedRun()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake
        {
            Intercept = r => r.Path.Contains($"{A}/jobs/instances/", StringComparison.Ordinal) ? throw new HttpRequestException("Connection reset.") : null,
        };
        Assert.Equal(ExitCodes.Api, Run(fake, target: All));
        Assert.Contains(
            "run status unknown Load Sales (aaaaaaa) in Dev (1111111): Connection reset. It may be running in the service · job job-aaaa",
            Unwrapped(scope),
            StringComparison.Ordinal);
        Assert.Contains("run completed Load Stock", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusedConnectionOnStartIsAFailure()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake
        {
            Intercept = r => r.Method == HttpMethod.Post ? throw new HttpRequestException(HttpRequestError.ConnectionError, "Refused.") : null,
        };
        Assert.Equal(ExitCodes.Api, Run(fake));
        Assert.Contains("run failed Load Sales (aaaaaaa) in Dev (1111111): Refused.", Unwrapped(scope), StringComparison.Ordinal);
    }

    [Fact]
    public void InterruptStopsWaitingAndNamesTheJob()
    {
        using var scope = new ConsoleScope();
        using var cancel = new CancellationTokenSource();
        var fake = new Fake();
        fake.Statuses[A] = new(["InProgress"]);
        fake.Intercept = r =>
        {
            if (r.Path.Contains("/jobs/instances/", StringComparison.Ordinal))
            {
                cancel.CancelAfter(TimeSpan.FromMilliseconds(50));
            }

            return null;
        };

        // A real client sleep: the interrupt must end the wait, not only the next request.
        var started = System.Diagnostics.Stopwatch.StartNew();
        FabricClient RealSleep() => new(() => "tok", handler: fake.Http);
        Assert.Equal(ExitCodes.User, Run(fake, target: All, cancel: cancel.Token, makeClient: RealSleep));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(4), started.Elapsed.ToString());
        Assert.Contains(
            "Stopped waiting. The pipeline run continues in the service: Load Sales (aaaaaaa) · job job-aaaa", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Single(fake.Started);
    }

    [Fact]
    public void InterruptDuringNoWaitStopsBeforeTheNextStart()
    {
        using var scope = new ConsoleScope();
        using var cancel = new CancellationTokenSource();
        var fake = new Fake();
        fake.Intercept = r =>
        {
            if (r.Method == HttpMethod.Post)
            {
                cancel.Cancel();
            }

            return null;
        };
        Assert.Equal(ExitCodes.User, Run(fake, target: All, noWait: true, cancel: cancel.Token));
        Assert.Contains("run started Load Sales", scope.Out.Output, StringComparison.Ordinal);
        Assert.Single(fake.Started);
    }

    [Fact]
    public void ConfirmNamesEveryTarget()
    {
        using var scope = new ConsoleScope("n\n");
        var fake = new Fake();
        Assert.Equal(ExitCodes.User, Run(fake, target: $"{One},{B}", silent: false));
        Assert.Equal(
            "About to run pipeline(s):\n  - pipeline Load Sales (aaaaaaa) in Dev (1111111)\n  - pipeline Load Stock (bbbbbbb) in Dev (1111111)\nAre you sure? [y/N]: ",
            Echo.StripAnsi(scope.Out.Output).Replace("\r", string.Empty, StringComparison.Ordinal));
        Assert.Empty(fake.Started);
    }

    [Fact]
    public void PipelineProgressShowsInTheSpinnerAndNeverFailsTheRun()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake();
        fake.Statuses[A] = new(["InProgress", "InProgress"]);
        Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.PipelineRun));
        Assert.Contains("pipeline: running (Load Sales) · 1/3 Wait1…", scope.Err.Output, StringComparison.Ordinal);
        Assert.Single(fake.Http.Requests, r => r.Path.EndsWith("/getDefinition", StringComparison.Ordinal));
        var query = fake.Http.Requests.First(r => r.Path.EndsWith("/queryactivityruns", StringComparison.Ordinal));
        Assert.Contains("/pipelineruns/job-aaaa/", query.Path, StringComparison.Ordinal);
        Assert.True(string.CompareOrdinal(query.Json.Str("lastUpdatedAfter"), query.Json.Str("lastUpdatedBefore")) < 0);

        foreach (var broken in new[] { "/getDefinition", "/queryactivityruns" })
        {
            var failing = new Fake { Intercept = r => r.Path.EndsWith(broken, StringComparison.Ordinal) ? MockHttp.Respond(500) : null };
            failing.Statuses[A] = new(["InProgress"]);
            Assert.Equal(ExitCodes.Ok, Run(failing, ItemJobSpecs.PipelineRun));
        }
    }

    [Fact]
    public void SemanticModelRefreshUsesPowerBi()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Type = "SemanticModel" };
        Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.SemanticModelRefresh));
        Assert.Contains("refresh completed Load Sales (aaaaaaa) in Dev (1111111)", scope.Out.Output, StringComparison.Ordinal);
        Assert.EndsWith($"/groups/{WS}/datasets/{A}/refreshes", Assert.Single(fake.Started), StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.SemanticModelRefresh, noWait: true));
        Assert.Contains("refresh started Load Sales (aaaaaaa) in Dev (1111111) · job rf-1", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DataflowRefreshAppliesSavedChanges()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Type = "Dataflow" };
        Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.DataflowRefresh));
        var start = fake.Http.Requests.Single(r => r.Path.EndsWith("/jobs/Refresh/instances", StringComparison.Ordinal));
        Assert.Equal("ApplyChangesIfNeeded", start.Json.Obj("executionData").Str("executeOption"));
    }

    [Fact]
    public void ProgressCountsTopLevelAndPrefersInProgress()
    {
        var names = PipelineProgress.TopLevelActivityNames(JsonNode.Parse(Content));
        Assert.Equal(["Wait1", "ForEachTable", "Notify"], names);
        Assert.Empty(PipelineProgress.TopLevelActivityNames(new JsonObject()));
        Assert.Empty(PipelineProgress.TopLevelActivityNames(JsonNode.Parse("""{"properties": {"activities": "nope"}}""")));
        Assert.Null(PipelineProgress.Describe(names, []));
        Assert.Equal("2/3 CopyTable", PipelineProgress.Describe(names, [
            Run("ForEachTable", "InProgress", "2"), Run("Wait1", "Succeeded", "1"),
            Run("CopyTable", "InProgress", "3"), Run("CopyTable", "Succeeded", "4")]));
        Assert.Equal("2/3 Notify", PipelineProgress.Describe(names, [Run("Notify", "Succeeded", "5"), Run("Wait1", "Succeeded", "1")]));
        Assert.Equal("Copy1", PipelineProgress.Describe([], [Run("Copy1", "InProgress", "1")]));
    }

    [Fact]
    public void ProgressWithoutAJobIdDoesNothing()
    {
        var fake = new Fake();
        Assert.Null(PipelineProgress.For(fake.Http.Fabric(), new Target(WS, A), new ItemJobStart(WS, A, "Pipeline", null, null, 1))());
        Assert.Empty(fake.Http.Requests);
    }

    [Theory]
    [InlineData("notebook", "run")]
    [InlineData("pipeline", "run")]
    [InlineData("dataflow", "refresh")]
    [InlineData("semantic-model", "refresh")]
    public void HelpListsFlags(string group, string verb)
    {
        using var output = new StringWriter();
        Assert.Equal(ExitCodes.Ok, CliApp.Invoke([group, verb, "--help"], output, output, _ => null));
        var text = Echo.StripAnsi(output.ToString());
        Assert.All(["--no-wait", "-w", "--target", "--manifest", "--filter", "--silent", "--dry-run", "--notify"], flag => Assert.Contains(flag, text, StringComparison.Ordinal));
        Assert.DoesNotContain("--origin", text, StringComparison.Ordinal);
        Assert.Equal(verb == "run", text.Contains("--parameter", StringComparison.Ordinal));
    }

    [Fact]
    public void NotebookParametersAreSentTyped()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Type = "Notebook" };
        Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.NotebookRun, parameters: ["env=prod", "n:int=5", "rate:float=0.5", "debug:bool=true", "q=a=b,c"]));
        var start = fake.Http.Requests.Single(r => r.Path.EndsWith("/jobs/RunNotebook/instances", StringComparison.Ordinal));
        Assert.Equal(
            """{"executionData":{"parameters":{"env":{"value":"prod","type":"string"},"n":{"value":5,"type":"int"},"rate":{"value":0.5,"type":"float"},"debug":{"value":true,"type":"bool"},"q":{"value":"a=b,c","type":"string"}}}}""",
            start.Json!.ToJsonString());
    }

    [Fact]
    public void NoParametersSendsNoBody()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Type = "Notebook" };
        Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.NotebookRun));
        Assert.Empty(fake.Http.Requests.Single(r => r.Path.EndsWith("/jobs/RunNotebook/instances", StringComparison.Ordinal)).Body);
    }

    [Fact]
    public void ParametersShowInDryRunAndConfirm()
    {
        var fake = new Fake { Type = "Notebook" };
        using (var scope = new ConsoleScope())
        {
            Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.NotebookRun, dryRun: true, parameters: ["env=prod", "n:int=5"]));
            Assert.Contains(
                "[dry-run] would run notebook Load Sales (aaaaaaa) in Dev (1111111) · parameters: env=prod, n=5", scope.Out.Output, StringComparison.Ordinal);
        }

        using (var scope = new ConsoleScope("n\n"))
        {
            Assert.Equal(ExitCodes.User, Run(fake, ItemJobSpecs.NotebookRun, silent: false, parameters: ["env=prod"]));
            Assert.Contains("  - notebook Load Sales (aaaaaaa) in Dev (1111111) · parameters: env=prod", Echo.StripAnsi(scope.Out.Output), StringComparison.Ordinal);
        }

        Assert.Empty(fake.Started);
    }

    [Theory]
    [InlineData("n:int=x", "--parameter n: 'x' is not a valid int.")]
    [InlineData("novalue", "must look like name=value")]
    public void BadParametersStopBeforeAnyRequest(string parameter, string message)
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Type = "Notebook" };
        Assert.Equal(ExitCodes.User, Run(fake, ItemJobSpecs.NotebookRun, parameters: [parameter]));
        Assert.Contains(message, Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(fake.Http.Requests);
    }

    private const string Declared = """
        {"properties": {"activities": [], "parameters": {
          "s": {"type": "String"}, "n": {"type": "Int", "defaultValue": 1}, "f": {"type": "Float"}, "b": {"type": "Bool"},
          "arr": {"type": "Array"}, "obj": {"type": "Object"}, "sec": {"type": "SecureString"}}}}
        """;

    [Fact]
    public void PipelineParametersFollowTheDeclaredTypes()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Definition = Declared };
        Assert.Equal(ExitCodes.Ok, Run(
            fake,
            ItemJobSpecs.PipelineRun,
            parameters: ["s=x", "n=5", "f=0.5", "b=false", "arr=[1, \"a\"]", "obj={\"k\": 2}", "sec:string=pw"]));
        var start = fake.Http.Requests.Single(r => r.Path.EndsWith("/jobs/Pipeline/instances", StringComparison.Ordinal));
        Assert.Equal(
            """{"executionData":{"parameters":{"s":"x","n":5,"f":0.5,"b":false,"arr":[1,"a"],"obj":{"k":2},"sec":"pw"}}}""",
            start.Json!.ToJsonString());
    }

    [Theory]
    [InlineData("missing=1", "pipeline Load Sales (aaaaaaa) in Dev (1111111): --parameter missing: the pipeline has no such parameter; it declares arr, b, f, n, obj, s, sec.")]
    [InlineData("n=five", "--parameter n: 'five' is not a valid int.")]
    [InlineData("n:string=5", "--parameter n: the pipeline declares it as int, not string.")]
    [InlineData("arr={}", "--parameter arr: '{}' is not a JSON array.")]
    public void BadPipelineParametersStopBeforeAnyStart(string parameter, string message)
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Definition = Declared };
        Assert.Equal(ExitCodes.User, Run(fake, ItemJobSpecs.PipelineRun, dryRun: true, parameters: [parameter]));
        Assert.Contains(message, Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(fake.Started);
    }

    [Fact]
    public void PipelineWithoutDeclaredParameters()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake();
        Assert.Equal(ExitCodes.User, Run(fake, ItemJobSpecs.PipelineRun, parameters: ["a=1"]));
        Assert.Contains("--parameter a: the pipeline declares no parameters.", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(fake.Started);
    }

    [Fact]
    public void PipelineDryRunChecksParametersAndStartsNothing()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Definition = Declared };
        Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.PipelineRun, target: $"{One},{B}", dryRun: true, parameters: ["n=2"]));
        Assert.Equal(2, fake.Http.Requests.Count(r => r.Path.EndsWith("/getDefinition", StringComparison.Ordinal)));
        Assert.Contains("· parameters: n=2", scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(fake.Started);
    }

    [Fact]
    public void ManifestParametersApplyPerEntryAndCliWins()
    {
        using var tmp = new TempDir();
        using var scope = new ConsoleScope();
        var fake = new Fake { Type = "Notebook" };
        var manifest = tmp.Write("runs.ftdep", $$$"""
            {"schemaVersion": 3, "kind": "pack", "entries": [
              {"kind": "notebook", "workspaceId": "{{{WS}}}", "itemId": "{{{A}}}", "file": "a.ipynb", "parameters": {"env": "dev", "n": 5, "debug": true}},
              {"kind": "notebook", "workspaceId": "{{{WS}}}", "itemId": "{{{B}}}", "file": "b.ipynb"}]}
            """);
        Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.NotebookRun, target: null, manifest: manifest, parameters: ["env=prod"]));
        var bodies = fake.Http.Requests.Where(r => r.Path.EndsWith("/jobs/RunNotebook/instances", StringComparison.Ordinal)).Select(r => r.Json!.ToJsonString()).ToList();
        Assert.Equal(
            [
                """{"executionData":{"parameters":{"n":{"value":5,"type":"int"},"debug":{"value":true,"type":"bool"},"env":{"value":"prod","type":"string"}}}}""",
                """{"executionData":{"parameters":{"env":{"value":"prod","type":"string"}}}}""",
            ],
            bodies);
    }

    [Fact]
    public void ManifestParametersShowPerTargetAndTargetFlagIgnoresThem()
    {
        using var tmp = new TempDir();
        var fake = new Fake { Definition = Declared };
        var manifest = tmp.Write("runs.ftdep", $$$"""
            {"schemaVersion": 3, "kind": "pack", "entries": [
              {"kind": "pipeline", "workspaceId": "{{{WS}}}", "itemId": "{{{A}}}", "file": "a.DataPipeline", "parameters": {"f": 2, "arr": ["x"]}},
              {"kind": "pipeline", "workspaceId": "{{{WS}}}", "itemId": "{{{B}}}", "file": "b.DataPipeline"}]}
            """);
        using (var scope = new ConsoleScope())
        {
            Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.PipelineRun, target: null, manifest: manifest, dryRun: true));
            var output = Echo.StripAnsi(scope.Out.Output);
            Assert.Contains("Load Sales (aaaaaaa) in Dev (1111111) · parameters: f=2, arr=[\"x\"]", output, StringComparison.Ordinal);
            Assert.Contains("Load Stock (bbbbbbb) in Dev (1111111)\n", output.Replace("\r", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        }

        using (var scope = new ConsoleScope())
        {
            Assert.Equal(ExitCodes.Ok, Run(fake, ItemJobSpecs.PipelineRun, manifest: manifest, dryRun: true));
            Assert.DoesNotContain("parameters:", scope.Out.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void JobsWithoutParametersRejectThem()
    {
        using var scope = new ConsoleScope();
        var fake = new Fake { Type = "Dataflow" };
        Assert.Equal(ExitCodes.User, Run(fake, ItemJobSpecs.DataflowRefresh, parameters: ["a=1"]));
        Assert.Contains("dataflow refresh does not take --parameter.", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(fake.Http.Requests);
    }
}
