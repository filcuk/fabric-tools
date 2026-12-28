using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Kinds.Pipeline;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;

namespace FabricTools.Tests;

/// <summary>DataPipeline definition, ops, compare, dry-run and confirm (ports tests/test_pipeline_*.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class PipelineTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string PL = "22222222-2222-2222-2222-222222222222";
    private const string Origin = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Created = "99999999-9999-9999-9999-999999999999";
    private const string PlatformJson = """{"metadata":{"type":"DataPipeline","displayName":"ETL"}}""";

    private static JsonObject Content(int waitSeconds = 10, string? notebookId = null)
    {
        var typeProperties = notebookId is null
            ? new JsonObject { ["waitTimeInSeconds"] = waitSeconds }
            : new JsonObject { ["notebookId"] = notebookId, ["workspaceId"] = WS };
        return new JsonObject
        {
            ["properties"] = new JsonObject
            {
                ["description"] = "etl",
                ["activities"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Wait_1",
                    ["type"] = "Wait",
                    ["dependsOn"] = new JsonArray(),
                    ["typeProperties"] = typeProperties,
                }),
            },
        };
    }

    private static JsonObject Part(string path, string text) => new()
    {
        ["path"] = path,
        ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        ["payloadType"] = "InlineBase64",
    };

    private static JsonObject Definition(int waitSeconds = 10, bool withPlatform = true, string? schedules = null, string? notebookId = null)
    {
        var parts = new JsonArray(Part("pipeline-content.json", Content(waitSeconds, notebookId).ToJsonString()));
        if (withPlatform)
        {
            parts.Add(Part(".platform", PlatformJson));
        }

        if (schedules is not null)
        {
            parts.Add(Part(".schedules", schedules));
        }

        return new JsonObject { ["parts"] = parts };
    }

    private static string WriteFolder(TempDir tmp, string relative, int waitSeconds = 10, bool withPlatform = true, string? schedules = null)
    {
        tmp.Write($"{relative}/pipeline-content.json", Content(waitSeconds).ToJsonString() + "\n");
        if (withPlatform)
        {
            tmp.Write($"{relative}/.platform", PlatformJson);
        }

        if (schedules is not null)
        {
            tmp.Write($"{relative}/.schedules", schedules);
        }

        return tmp.Combine(relative);
    }

    private static List<string> PartPaths(JsonNode? definition) =>
        [.. definition!["parts"]!.AsArray().Select(p => p!["path"]!.GetValue<string>())];

    private static string PartText(JsonNode? definition, string path) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(
            definition!["parts"]!.AsArray().First(p => p!["path"]!.GetValue<string>() == path)!["payload"]!.GetValue<string>()));

    /// <summary>Fabric fake: getDefinition per item, create, updateDefinition, delete.</summary>
    private sealed class Fake
    {
        public Fake()
        {
            Http = new MockHttp(Handle);
            Client = Http.Fabric();
        }

        public Dictionary<string, JsonObject> Definitions { get; } = new()
        {
            [PL] = Definition(10),
            [Origin] = Definition(20),
        };

        public MockHttp Http { get; }

        public FabricClient Client { get; }

        public List<JsonNode?> Creates { get; } = [];

        public JsonNode? LastCreate => Creates.Count > 0 ? Creates[^1] : null;

        public SeenRequest? LastUpdate { get; private set; }

        public List<string> DefinitionGets => [.. Http.Requests.Where(r => r.Path.EndsWith("/getDefinition", StringComparison.Ordinal)).Select(r => r.Path)];

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (request.Method == HttpMethod.Get && path.Contains("/items/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["displayName"] = "Origin Pipeline", ["type"] = "DataPipeline" });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "Dev" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/dataPipelines/", path, StringComparison.Ordinal);
                var id = path.Split('/')[^2];
                return Definitions.TryGetValue(id, out var definition)
                    ? MockHttp.Respond(200, new JsonObject { ["definition"] = definition.DeepClone() })
                    : MockHttp.Respond(404, new JsonObject { ["errorCode"] = "ItemNotFound", ["message"] = "missing" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/items", StringComparison.Ordinal))
            {
                Creates.Add(request.Json);
                return MockHttp.Respond(201, new JsonObject { ["id"] = Created, ["type"] = "DataPipeline", ["displayName"] = "ETL" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/dataPipelines/", path, StringComparison.Ordinal);
                LastUpdate = request;
                return MockHttp.Respond(200);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    // --- definition (tests/test_pipeline_definition.py) ---

    [Fact]
    public void DetectAndDisplayName()
    {
        using var tmp = new TempDir();
        var folder = Directory.CreateDirectory(tmp.Combine("ETL.DataPipeline")).FullName;
        Assert.Equal(folder, PipelineDefinition.DetectPath(folder));
        Assert.Equal("ETL", PipelineDefinition.DisplayNameFromPath(folder));
        Assert.Equal("x", PipelineDefinition.DisplayNameFromPath(tmp.Combine("x.datapipeline")));
        var bare = WriteFolder(tmp, "plain");
        Assert.Equal(bare, PipelineDefinition.DetectPath(bare));
        Assert.Equal(tmp.Combine("Nightly.DataPipeline"), PipelineDefinition.DetectPath(tmp.Combine("Nightly")));
    }

    [Fact]
    public void ValidateRequiresContentWithProperties()
    {
        using var tmp = new TempDir();
        var folder = Directory.CreateDirectory(tmp.Combine("Empty.DataPipeline")).FullName;
        var missing = Assert.Throws<PipelineDefinitionException>(() => PipelineDefinition.ValidateLocal(folder));
        Assert.Equal($"DataPipeline folder is missing 'pipeline-content.json': {folder}", missing.Message);

        tmp.Write("Empty.DataPipeline/pipeline-content.json", """{"name":"x"}""");
        var noProps = Assert.Throws<PipelineDefinitionException>(() => PipelineDefinition.ValidateLocal(folder));
        Assert.EndsWith(": missing object 'properties'", noProps.Message, StringComparison.Ordinal);
        Assert.Equal("etl", PipelineDefinition.LoadContent(Path.Combine(WriteFolder(tmp, "Ok.DataPipeline"), "pipeline-content.json"))["properties"]!["description"]!.GetValue<string>());
    }

    [Fact]
    public void PackDefaultOmitsSchedulesAndIncludeAddsThem()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "ETL.DataPipeline", schedules: """{"schedules":[]}""");
        var pipelineOnly = PipelineDefinition.PackDefinition(folder);
        Assert.Equal(["pipeline-content.json", ".platform"], PartPaths(pipelineOnly));
        Assert.True(PipelineDefinition.DefinitionHasPlatform(pipelineOnly));
        Assert.Equal(["pipeline-content.json", ".platform", ".schedules"], PartPaths(PipelineDefinition.PackDefinition(folder, includeSchedules: true)));
        Assert.Equal(["pipeline-content.json"], PartPaths(PipelineDefinition.PackDefinition(WriteFolder(tmp, "Min.DataPipeline", withPlatform: false))));
    }

    [Fact]
    public void UnpackDefaultSkipsAndRemovesLeftoverSchedules()
    {
        using var tmp = new TempDir();
        var dest = tmp.Combine("Out.DataPipeline");
        tmp.Write("Out.DataPipeline/.schedules", "old");
        PipelineDefinition.UnpackDefinition(Definition(schedules: """{"schedules":[]}"""), dest);
        Assert.False(File.Exists(Path.Combine(dest, ".schedules")));
        Assert.True(File.Exists(Path.Combine(dest, ".platform")));

        PipelineDefinition.UnpackDefinition(Definition(schedules: """{"schedules":[]}"""), dest, includeSchedules: true);
        Assert.Equal("""{"schedules":[]}""", File.ReadAllText(Path.Combine(dest, ".schedules")));
    }

    [Fact]
    public void UnpackRejectsBadDefinitions()
    {
        var missing = new JsonObject { ["parts"] = new JsonArray(Part(".platform", PlatformJson)) };
        Assert.Equal(
            "Definition is missing required part(s): pipeline-content.json",
            Assert.Throws<PipelineDefinitionException>(() => PipelineDefinition.UnpackDefinition(missing, "unused")).Message);
        Assert.Equal(
            "Definition response has no parts",
            Assert.Throws<PipelineDefinitionException>(() => PipelineDefinition.UnpackDefinition(new JsonObject { ["parts"] = new JsonArray() }, "unused")).Message);
        var wrongType = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["path"] = "pipeline-content.json", ["payload"] = "e30=", ["payloadType"] = "Text" }) };
        Assert.Contains("Unsupported payloadType 'Text'", Assert.Throws<PipelineDefinitionException>(() => PipelineDefinition.PartPayloads(wrongType)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutSchedulesReturnsSameObjectWhenNothingRemoved()
    {
        var stripped = PipelineDefinition.WithoutSchedules(Definition(withPlatform: false, schedules: """{"schedules":[]}"""));
        Assert.Equal(["pipeline-content.json"], PartPaths(stripped));
        Assert.Same(stripped, PipelineDefinition.WithoutSchedules(stripped));
    }

    [Fact]
    public void WithRemoteSchedulesReplacesSourceSchedules()
    {
        var source = Definition(withPlatform: false, schedules: """{"schedules":[{"name":"src"}]}""");
        var remote = Definition(withPlatform: false, schedules: """{"schedules":[{"name":"remote"}]}""");
        var (merged, preserved) = PipelineDefinition.WithRemoteSchedules(source, remote);
        Assert.True(preserved);
        Assert.Equal(["pipeline-content.json", ".schedules"], PartPaths(merged));
        Assert.Contains("remote", PartText(merged, ".schedules"), StringComparison.Ordinal);
        Assert.DoesNotContain("src", PartText(merged, ".schedules"), StringComparison.Ordinal);
        Assert.False(PipelineDefinition.WithRemoteSchedules(source, Definition()).Preserved);
    }

    [Fact]
    public void DiffTextWhitelist()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "Diff.DataPipeline", schedules: """{"schedules":[{"name":"daily"}]}""");
        var text = PipelineDefinition.FolderToDiffText(folder);
        Assert.StartsWith("=== pipeline-content.json ===\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain(".schedules", text, StringComparison.Ordinal);
        Assert.DoesNotContain(".platform", text, StringComparison.Ordinal);
        var definition = PipelineDefinition.PackDefinition(folder, includeSchedules: true);
        Assert.DoesNotContain(".schedules", PipelineDefinition.DefinitionToDiffText(definition), StringComparison.Ordinal);
        Assert.Contains("=== .schedules ===\n", PipelineDefinition.FolderToDiffText(folder, includeSchedules: true), StringComparison.Ordinal);
        Assert.Contains("=== .schedules ===\n", PipelineDefinition.DefinitionToDiffText(definition, includeSchedules: true), StringComparison.Ordinal);
    }

    [Fact]
    public void DiffTextMatchesPython()
    {
        foreach (var node in Golden.Load("pipeline/diff_cases.json")["texts"]!.AsArray())
        {
            var payloads = node!["payloads"]!.AsObject().ToDictionary(kv => kv.Key, kv => Convert.FromBase64String(kv.Value!.GetValue<string>()));
            Assert.Equal(
                node["text"]!.GetValue<string>(),
                PipelineDefinition.PayloadsToDiffText(payloads, node["includeSchedules"]!.GetValue<bool>()));
        }
    }

    // --- ops (tests/test_pipeline_ops.py) ---

    [Fact]
    public void DownloadWritesFolderAndAppendsSuffix()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[PL] = Definition(schedules: """{"schedules":[]}""");
        var result = PipelineOps.Download(fake.Client, new WorkItem(new Target(WS, PL), tmp.Combine("out")));
        Assert.True(result.Ok, result.Message);
        var dest = tmp.Combine("out.DataPipeline");
        Assert.True(File.Exists(Path.Combine(dest, "pipeline-content.json")));
        Assert.False(File.Exists(Path.Combine(dest, ".schedules")));
        Assert.True(PipelineOps.Download(fake.Client, new WorkItem(new Target(WS, PL), dest), includeSchedules: true).Ok);
        Assert.True(File.Exists(Path.Combine(dest, ".schedules")));
    }

    [Fact]
    public void DownloadMissingRemoteFails()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions.Remove(PL);
        var result = PipelineOps.Download(fake.Client, new WorkItem(new Target(WS, PL), tmp.Combine("out.DataPipeline")));
        Assert.False(result.Ok);
        Assert.StartsWith("download failed ", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeployCreateFromFolderOmitsSchedules()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "ETL.DataPipeline", schedules: """{"schedules":[]}""");
        var result = PipelineOps.Deploy(fake.Client, new WorkItem(new Target(WS), folder));
        Assert.True(result.Ok, result.Message);
        Assert.Equal($"created ETL (9999999) from {Display.DisplayFormat.FormatLocalPath(folder)}", result.Message);
        Assert.Equal("ETL", fake.LastCreate!["displayName"]!.GetValue<string>());
        Assert.Equal("DataPipeline", fake.LastCreate["type"]!.GetValue<string>());
        Assert.DoesNotContain(".schedules", PartPaths(fake.LastCreate["definition"]));
        Assert.Empty(fake.DefinitionGets);
    }

    [Fact]
    public void DeployCreateFromOriginUsesOriginName()
    {
        var fake = new Fake();
        var result = PipelineOps.Deploy(fake.Client, new WorkItem(new Target(WS), null, new Target(WS, Origin)));
        Assert.True(result.Ok, result.Message);
        Assert.Equal("Origin Pipeline", fake.LastCreate!["displayName"]!.GetValue<string>());
    }

    [Fact]
    public void DeployOverwriteDefaultPreservesRemoteSchedules()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[PL] = Definition(schedules: """{"schedules":[{"name":"remote"}]}""");
        var folder = WriteFolder(tmp, "ETL.DataPipeline", schedules: """{"schedules":[{"name":"local"}]}""");
        var result = PipelineOps.Deploy(fake.Client, new WorkItem(new Target(WS, PL), folder));
        Assert.True(result.Ok, result.Message);
        Assert.EndsWith(" (preserved remote schedules)", result.Message, StringComparison.Ordinal);
        var sent = fake.LastUpdate!.Json!["definition"];
        Assert.Contains("remote", PartText(sent, ".schedules"), StringComparison.Ordinal);
        Assert.Equal("?updateMetadata=true", fake.LastUpdate.Uri.Query);
        Assert.Single(fake.DefinitionGets);
    }

    [Fact]
    public void DeployOverwriteWithoutRemoteSchedulesSendsNone()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = PipelineOps.Deploy(
            fake.Client, new WorkItem(new Target(WS, PL), WriteFolder(tmp, "ETL.DataPipeline", withPlatform: false, schedules: "{}")));
        Assert.True(result.Ok, result.Message);
        Assert.DoesNotContain("preserved", result.Message, StringComparison.Ordinal);
        Assert.Equal(["pipeline-content.json"], PartPaths(fake.LastUpdate!.Json!["definition"]));
        Assert.Equal(string.Empty, fake.LastUpdate.Uri.Query);
    }

    [Fact]
    public void DeployOverwriteIncludeSchedulesSendsSourceWithoutPreserveFetch()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[PL] = Definition(schedules: """{"schedules":[{"name":"remote"}]}""");
        var folder = WriteFolder(tmp, "ETL.DataPipeline", schedules: """{"schedules":[{"name":"local"}]}""");
        var result = PipelineOps.Deploy(fake.Client, new WorkItem(new Target(WS, PL), folder), includeSchedules: true);
        Assert.True(result.Ok);
        Assert.DoesNotContain("preserved", result.Message, StringComparison.Ordinal);
        Assert.Contains("local", PartText(fake.LastUpdate!.Json!["definition"], ".schedules"), StringComparison.Ordinal);
        Assert.Empty(fake.DefinitionGets);
    }

    [Fact]
    public void DeployFromOriginSchedules()
    {
        var fake = new Fake();
        fake.Definitions[Origin] = Definition(20, schedules: """{"schedules":[{"name":"origin"}]}""");
        fake.Definitions[PL] = Definition(schedules: """{"schedules":[{"name":"target"}]}""");
        var item = new WorkItem(new Target(WS, PL), null, new Target(WS, Origin));

        var included = PipelineOps.Deploy(fake.Client, item, includeSchedules: true);
        Assert.True(included.Ok);
        Assert.Contains("origin", PartText(fake.LastUpdate!.Json!["definition"], ".schedules"), StringComparison.Ordinal);
        Assert.Equal([$"/v1/workspaces/{WS}/dataPipelines/{Origin}/getDefinition"], fake.DefinitionGets);

        var preserved = PipelineOps.Deploy(fake.Client, item);
        Assert.EndsWith(" (preserved remote schedules)", preserved.Message, StringComparison.Ordinal);
        Assert.Contains("target", PartText(fake.LastUpdate!.Json!["definition"], ".schedules"), StringComparison.Ordinal);
        Assert.Equal(3, fake.DefinitionGets.Count);
    }

    [Fact]
    public void DeploySourceBadFolder()
    {
        using var tmp = new TempDir();
        tmp.Write("not-a-pipeline.json", "{}");
        var result = PipelineOps.Deploy(new Fake().Client, new WorkItem(new Target(WS, PL), tmp.Combine("not-a-pipeline.json")));
        Assert.False(result.Ok);
        Assert.StartsWith("deploy source failed: ", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteUsesDataPipelinesRoute()
    {
        var fake = new Fake();
        Assert.True(PipelineOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS, PL), null)])[0].Ok);
        Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Delete && r.Path.EndsWith($"/{WS}/dataPipelines/{PL}", StringComparison.Ordinal));
        Assert.False(PipelineOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS), null)])[0].Ok);
    }

    [Fact]
    public void DeployOriginCacheDoesNotCrossContaminateMaps()
    {
        const string dev = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaab";
        const string test = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        const string prod = "cccccccc-cccc-cccc-cccc-cccccccccccc";
        var fake = new Fake();
        fake.Definitions[Origin] = Definition(withPlatform: false, notebookId: dev);
        var results = PipelineOps.RunDeployBatch(
            fake.Client,
            [new WorkItem(new Target(WS), null, new Target(WS, Origin)), new WorkItem(new Target(PL), null, new Target(WS, Origin))],
            guidMaps: [new Dictionary<string, string> { [dev] = test }, new Dictionary<string, string> { [dev] = prod }]);
        Assert.All(results, r => Assert.True(r.Ok, r.Message));
        Assert.Contains("remapped 1 GUID(s)", results[0].Message, StringComparison.Ordinal);
        Assert.Equal(2, fake.Creates.Count);
        Assert.Contains(test, PartText(fake.Creates[0]!["definition"], "pipeline-content.json"), StringComparison.Ordinal);
        Assert.Contains(prod, PartText(fake.Creates[1]!["definition"], "pipeline-content.json"), StringComparison.Ordinal);
        Assert.Single(fake.DefinitionGets);
    }

    // --- compare (tests/test_pipeline_compare.py) ---

    [Fact]
    public void CompareIgnoresPlatformAndDefaultOmitsSchedules()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[PL] = Definition(withPlatform: false, schedules: """{"schedules":[{"name":"remote"}]}""");
        tmp.Write("ETL.DataPipeline/.platform", """{"config":{"logicalId":"other"}}""");
        var folder = WriteFolder(tmp, "ETL.DataPipeline", withPlatform: false, schedules: """{"schedules":[{"name":"local"}]}""");
        var same = PipelineOps.Compare(fake.Client, new WorkItem(new Target(WS, PL), folder));
        Assert.True(same.Ok && same.Identical, same.Error);

        var withSchedules = PipelineOps.Compare(fake.Client, new WorkItem(new Target(WS, PL), folder), includeSchedules: true);
        Assert.True(withSchedules.Ok && !withSchedules.Identical);
        Assert.Contains("-      \"name\": \"remote\"\n+      \"name\": \"local\"\n", withSchedules.DiffText, StringComparison.Ordinal);
    }

    [Fact]
    public void CompareReportsDiffAndOriginToTarget()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "ETL.DataPipeline", waitSeconds: 99);
        var diff = PipelineOps.Compare(fake.Client, new WorkItem(new Target(WS, PL), folder));
        Assert.True(diff.Ok && !diff.Identical);
        Assert.Contains("-          \"waitTimeInSeconds\": 10\n+          \"waitTimeInSeconds\": 99\n", diff.DiffText, StringComparison.Ordinal);

        var origin = PipelineOps.Compare(fake.Client, new WorkItem(new Target(WS, PL), null, new Target(WS, Origin)));
        Assert.True(origin.Ok && !origin.Identical);
        Assert.StartsWith($"--- target:{WS}:{PL}\n+++ origin:{WS}:{Origin}\n", origin.DiffText, StringComparison.Ordinal);
    }

    [Fact]
    public void CompareFailures()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var bad = PipelineOps.Compare(fake.Client, new WorkItem(new Target(WS, PL), tmp.Combine("Nope.DataPipeline")));
        Assert.Equal($"DataPipeline folder not found: {tmp.Combine("Nope.DataPipeline")}", bad.Error);

        fake.Definitions.Remove(PL);
        var missing = PipelineOps.Compare(fake.Client, new WorkItem(new Target(WS, PL), WriteFolder(tmp, "ETL.DataPipeline")));
        Assert.StartsWith("failed to fetch remote definition: ", missing.Error, StringComparison.Ordinal);

        fake.Definitions[PL] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["path"] = "pipeline-content.json", ["payload"] = Convert.ToBase64String([0xff, 0xfe]), ["payloadType"] = "InlineBase64" }) };
        Assert.False(PipelineOps.Compare(fake.Client, new WorkItem(new Target(WS, PL), WriteFolder(tmp, "ETL.DataPipeline"))).Ok);
    }

    // --- dry-run, sync and confirm ---

    [Fact]
    public void DryRunLocalAndRemote()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "ETL.DataPipeline");
        using var scope = new ConsoleScope();
        var code = PipelineSync.RunPipelineCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [$"{WS}:{PL}"], OriginValues = [folder], DryRun = true, GetEnv = _ => null },
            makeClient: () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("(DataPipeline folder)", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target pipeline 'Origin Pipeline' (2222222) [deploy]", output, StringComparison.Ordinal);
        Assert.Null(fake.LastUpdate);
    }

    [Theory]
    [InlineData(false, false, "Pipeline-only: .schedules will not be sent (use --include-schedules / -i to sync schedules).")]
    [InlineData(false, true, "Source .schedules will be included when present (create has no existing schedule to preserve).")]
    [InlineData(true, false, "Pipeline-only: each target's existing .schedules will be reattached so remote schedules stay untouched (use --include-schedules / -i to sync schedules from the source).")]
    [InlineData(true, true, "Source .schedules will replace remote schedules (or clear them if the source has none).")]
    public void ConfirmDeployNamesScheduleHandling(bool overwrite, bool includeSchedules, string note)
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "ETL.DataPipeline");
        using var scope = new ConsoleScope("n\n");
        var code = PipelineSync.RunPipelineCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [overwrite ? $"{WS}:{PL}" : WS], OriginValues = [folder], GetEnv = _ => null },
            includeSchedules,
            () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.User, code);
        var local = Display.DisplayFormat.FormatLocalPath(folder);
        var line = overwrite
            ? $"About to overwrite remote pipeline(s):\n  - Origin Pipeline (2222222, type=DataPipeline) in Dev (1111111) with `{local}`\n"
            : $"About to create pipeline(s):\n  - 'ETL' in Dev (1111111) from `{local}`\n";
        Assert.Equal($"{line}{note}\nAre you sure? [y/N]: ", output);
        Assert.Null(fake.LastCreate);
        Assert.Null(fake.LastUpdate);
    }
}
