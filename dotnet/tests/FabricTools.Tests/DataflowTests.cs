using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Kinds.Dataflow;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;

namespace FabricTools.Tests;

/// <summary>Dataflow Gen2 definition, ops, compare and dry-run (ports tests/test_dataflow_*.py and dataflow cases of test_validate).</summary>
[Collection(SerialConsoleTests.Name)]
public class DataflowTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string DF = "22222222-2222-2222-2222-222222222222";
    private const string Origin = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Created = "99999999-9999-9999-9999-999999999999";
    private const string Mashup = "section Section1;\nshared Q1 = 1;\n";

    private static JsonObject Metadata(string name = "Sales", string formatVersion = DataflowDefinition.FormatVersion) => new()
    {
        ["formatVersion"] = formatVersion,
        ["name"] = name,
        ["queryGroups"] = new JsonArray(),
        ["queriesMetadata"] = new JsonObject(),
        ["connections"] = new JsonArray(),
    };

    private static JsonObject Part(string path, string text) => new()
    {
        ["path"] = path,
        ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        ["payloadType"] = "InlineBase64",
    };

    private static JsonObject Definition(string name = "Sales", string mashup = Mashup, bool withPlatform = true)
    {
        var parts = new JsonArray(Part("queryMetadata.json", Metadata(name).ToJsonString()), Part("mashup.pq", mashup));
        if (withPlatform)
        {
            parts.Add(Part(".platform", new JsonObject { ["metadata"] = new JsonObject { ["type"] = "Dataflow", ["displayName"] = name } }.ToJsonString()));
        }

        return new JsonObject { ["parts"] = parts };
    }

    private static string WriteFolder(
        TempDir tmp,
        string relative,
        string name = "Sales",
        string mashup = Mashup,
        bool withPlatform = true,
        JsonObject? metadata = null,
        string? mdfName = null)
    {
        tmp.Write($"{relative}/queryMetadata.json", (metadata ?? Metadata(name)).ToJsonString() + "\n");
        tmp.Write($"{relative}/mashup.pq", mashup);
        if (withPlatform)
        {
            tmp.Write($"{relative}/.platform", new JsonObject { ["metadata"] = new JsonObject { ["type"] = "Dataflow", ["displayName"] = name } }.ToJsonString());
        }

        if (mdfName is not null)
        {
            tmp.Write($"{relative}/{mdfName}", """{"name":"MDF"}""");
        }

        return tmp.Combine(relative);
    }

    /// <summary>Fabric fake: getDefinition per item, create, updateDefinition, delete, apply-changes job.</summary>
    private sealed class Fake
    {
        public Fake(bool failApplyChanges = false)
        {
            FailApplyChanges = failApplyChanges;
            Http = new MockHttp(Handle);
            Client = Http.Fabric();
        }

        public Dictionary<string, JsonObject> Definitions { get; } = new()
        {
            [DF] = Definition("Sales"),
            [Origin] = Definition("OriginFlow", "section Section1;\n"),
        };

        public bool FailApplyChanges { get; }

        public MockHttp Http { get; }

        public FabricClient Client { get; }

        public JsonNode? LastCreate { get; private set; }

        public SeenRequest? LastUpdate { get; private set; }

        public List<string> ApplyChanges { get; } = [];

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (request.Method == HttpMethod.Get && path.Contains("/items/", StringComparison.Ordinal) && !path.Contains("/jobs/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["displayName"] = "Origin Flow", ["type"] = "Dataflow" });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal) && !path.Contains("/jobs/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "Dev" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/dataflows/", path, StringComparison.Ordinal);
                var id = path.Split('/')[^2];
                return Definitions.TryGetValue(id, out var definition)
                    ? MockHttp.Respond(200, new JsonObject { ["definition"] = definition.DeepClone() })
                    : MockHttp.Respond(404, new JsonObject { ["errorCode"] = "ItemNotFound", ["message"] = "missing" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/items", StringComparison.Ordinal))
            {
                LastCreate = request.Json;
                return MockHttp.Respond(201, new JsonObject { ["id"] = Created, ["type"] = "Dataflow", ["displayName"] = "Sales" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/dataflows/", path, StringComparison.Ordinal);
                LastUpdate = request;
                return MockHttp.Respond(200);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/jobs/applyChanges/instances", StringComparison.Ordinal))
            {
                ApplyChanges.Add(path.Split('/')[^4]);
                return MockHttp.Respond(202, null, ("Location", $"https://api.fabric.microsoft.com/v1{path}/job1"), ("Retry-After", "0"));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/job1", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject
                {
                    ["status"] = FailApplyChanges ? "Failed" : "Completed",
                    ["failureReason"] = FailApplyChanges ? new JsonObject { ["message"] = "apply failed" } : null,
                });
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    // --- definition (tests/test_dataflow_definition.py) ---

    [Fact]
    public void DetectAndDisplayNameFromSuffix()
    {
        using var tmp = new TempDir();
        var folder = Directory.CreateDirectory(tmp.Combine("MyFlow.Dataflow")).FullName;
        Assert.Equal(folder, DataflowDefinition.DetectPath(folder));
        Assert.Equal("MyFlow", DataflowDefinition.DisplayNameFromPath(folder));
        Assert.Equal("other", DataflowDefinition.DisplayNameFromPath(tmp.Combine("other.dataflow")));
    }

    [Fact]
    public void DetectFolderWithRequiredFilesWithoutSuffix()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "plain-folder", withPlatform: false);
        Assert.Equal(folder, DataflowDefinition.DetectPath(folder));
        Assert.Equal(folder, DataflowDefinition.ValidateLocal(folder));
    }

    [Fact]
    public void DetectAppendsSuffix()
    {
        using var tmp = new TempDir();
        var file = tmp.Write("notes.txt", "nope");
        Assert.Equal(file + ".Dataflow", DataflowDefinition.DetectPath(file));
        Assert.Equal(tmp.Combine("Ingest.Dataflow"), DataflowDefinition.DetectPath(tmp.Combine("Ingest")));
    }

    [Fact]
    public void ValidateRequiresMetadataAndMashup()
    {
        using var tmp = new TempDir();
        var folder = Directory.CreateDirectory(tmp.Combine("Bad.Dataflow")).FullName;
        var missingMeta = Assert.Throws<DataflowDefinitionException>(() => DataflowDefinition.ValidateLocal(folder));
        Assert.Equal($"Dataflow folder is missing 'queryMetadata.json': {folder}", missingMeta.Message);
        tmp.Write("Bad.Dataflow/queryMetadata.json", Metadata().ToJsonString());
        var missingMashup = Assert.Throws<DataflowDefinitionException>(() => DataflowDefinition.ValidateLocal(folder));
        Assert.Contains("mashup.pq", missingMashup.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateRejectsBadFormatVersion()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "BadVersion.Dataflow", withPlatform: false, metadata: Metadata(formatVersion: "1"));
        var exc = Assert.Throws<DataflowDefinitionException>(() => DataflowDefinition.ValidateLocal(folder));
        Assert.EndsWith("formatVersion must be '202502' (got '1')", exc.Message, StringComparison.Ordinal);

        var missing = Metadata();
        missing.Remove("formatVersion");
        var none = Assert.Throws<DataflowDefinitionException>(() => DataflowDefinition.ValidateQueryMetadata(missing));
        Assert.Equal("queryMetadata.json: formatVersion must be '202502' (got None)", none.Message);
    }

    [Fact]
    public void ValidateRejectsEmptyMashup()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "EmptyMashup.Dataflow", mashup: string.Empty, withPlatform: false);
        var exc = Assert.Throws<DataflowDefinitionException>(() => DataflowDefinition.ValidateLocal(folder));
        Assert.Contains("mashup is empty", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadQueryMetadata()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "Sales.Dataflow", withPlatform: false);
        var loaded = DataflowDefinition.LoadQueryMetadata(Path.Combine(folder, "queryMetadata.json"));
        Assert.Equal("Sales", loaded["name"]!.GetValue<string>());
    }

    [Fact]
    public void PackUnpackRoundTrip()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "Sales.Dataflow", mdfName: "MDF transform.mdf");
        tmp.Write("Sales.Dataflow/notes.mdfx", "ignored");
        var definition = DataflowDefinition.PackDefinition(folder);
        Assert.True(DataflowDefinition.DefinitionHasPlatform(definition));
        Assert.Equal(
            ["queryMetadata.json", "mashup.pq", ".platform", "MDF transform.mdf"],
            definition["parts"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()));

        var output = tmp.Combine("Restored.Dataflow");
        Assert.Equal(output, DataflowDefinition.UnpackDefinition(definition, output));
        Assert.StartsWith("section", File.ReadAllText(Path.Combine(output, "mashup.pq")), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(output, "MDF transform.mdf")));
        Assert.True(File.Exists(Path.Combine(output, ".platform")));
    }

    [Fact]
    public void PackWithoutOptionalParts()
    {
        using var tmp = new TempDir();
        var definition = DataflowDefinition.PackDefinition(WriteFolder(tmp, "Minimal.Dataflow", withPlatform: false));
        Assert.False(DataflowDefinition.DefinitionHasPlatform(definition));
        Assert.Equal(2, definition["parts"]!.AsArray().Count);
    }

    [Fact]
    public void UnpackRejectsMissingRequiredPart()
    {
        var definition = new JsonObject { ["parts"] = new JsonArray(Part("mashup.pq", "section Section1;\n")) };
        var exc = Assert.Throws<DataflowDefinitionException>(() => DataflowDefinition.UnpackDefinition(definition, "unused.Dataflow"));
        Assert.Equal("Definition is missing required part(s): queryMetadata.json", exc.Message);
    }

    [Fact]
    public void PartPayloadsDecodeByFileName()
    {
        var payloads = DataflowDefinition.PartPayloads(Definition());
        Assert.Equal(Mashup, Encoding.UTF8.GetString(payloads["mashup.pq"]));
        Assert.Equal("Sales", JsonNode.Parse(payloads["queryMetadata.json"])!["name"]!.GetValue<string>());
    }

    [Fact]
    public void DiffTextMatchesPython()
    {
        var golden = Golden.Load("dataflow/diff_cases.json");
        foreach (var node in golden["texts"]!.AsArray())
        {
            var payloads = node!["payloads"]!.AsObject().ToDictionary(kv => kv.Key, kv => Convert.FromBase64String(kv.Value!.GetValue<string>()));
            Assert.Equal(node["text"]!.GetValue<string>(), DataflowDefinition.PayloadsToDiffText(payloads));
        }

        foreach (var node in golden["diffs"]!.AsArray())
        {
            var result = TextCompare.DiffTexts(
                "hdr", node!["left"]!.GetValue<string>(), node["right"]!.GetValue<string>(), "remote:ws:item", @"local:C:\x\Sales.Dataflow");
            Assert.Equal(node["identical"]!.GetValue<bool>(), result.Identical);
            Assert.Equal(node["diff"]!.GetValue<string>(), result.DiffText);
        }
    }

    // --- ops (tests/test_dataflow_ops.py) ---

    [Fact]
    public void DownloadWritesFolder()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = DataflowOps.Download(fake.Client, new WorkItem(new Target(WS, DF), tmp.Combine("out.Dataflow")));
        Assert.True(result.Ok, result.Message);
        Assert.True(File.Exists(tmp.Combine("out.Dataflow", "queryMetadata.json")));
        Assert.True(File.Exists(tmp.Combine("out.Dataflow", "mashup.pq")));
    }

    [Fact]
    public void DownloadAppendsKindSuffixForStem()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        Assert.True(DataflowOps.Download(fake.Client, new WorkItem(new Target(WS, DF), tmp.Combine("out.json"))).Ok);
        Assert.True(File.Exists(tmp.Combine("out.json.Dataflow", "queryMetadata.json")));
    }

    [Fact]
    public void DeployCreateFromFolder()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = DataflowOps.Deploy(fake.Client, new WorkItem(new Target(WS), WriteFolder(tmp, "MyFlow.Dataflow")));
        Assert.True(result.Ok, result.Message);
        Assert.Equal(Created, result.ItemId);
        Assert.Equal("Dataflow", fake.LastCreate!["type"]!.GetValue<string>());
        Assert.Equal("MyFlow", fake.LastCreate["displayName"]!.GetValue<string>());
        Assert.NotNull(fake.LastCreate["definition"]!["parts"]);
    }

    [Fact]
    public void DeployCreateFromOriginUsesOriginName()
    {
        var fake = new Fake();
        var result = DataflowOps.Deploy(fake.Client, new WorkItem(new Target(WS), null, new Target(WS, Origin)));
        Assert.True(result.Ok, result.Message);
        Assert.Equal("Origin Flow", fake.LastCreate!["displayName"]!.GetValue<string>());
    }

    [Fact]
    public void DeployOverwriteSetsUpdateMetadataOnlyWithPlatform()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var withPlatform = DataflowOps.Deploy(fake.Client, new WorkItem(new Target(WS, DF), WriteFolder(tmp, "Sales.Dataflow")));
        Assert.True(withPlatform.Ok);
        Assert.StartsWith("updated ", withPlatform.Message, StringComparison.Ordinal);
        Assert.Equal("?updateMetadata=true", fake.LastUpdate!.Uri.Query);

        DataflowOps.Deploy(fake.Client, new WorkItem(new Target(WS, DF), WriteFolder(tmp, "Bare.Dataflow", withPlatform: false)));
        Assert.Equal(string.Empty, fake.LastUpdate!.Uri.Query);
    }

    [Fact]
    public void DeployOverwriteFromOrigin()
    {
        var fake = new Fake();
        Assert.True(DataflowOps.Deploy(fake.Client, new WorkItem(new Target(WS, DF), null, new Target(WS, Origin))).Ok);
        Assert.NotNull(fake.LastUpdate);
    }

    [Fact]
    public void DeleteDataflow()
    {
        var fake = new Fake();
        Assert.True(DataflowOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS, DF), null)])[0].Ok);
        Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Delete && r.Path.EndsWith($"/{WS}/dataflows/{DF}", StringComparison.Ordinal));
        Assert.False(DataflowOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS), null)])[0].Ok);
    }

    [Fact]
    public void DeployCreateAppliesGuidMap()
    {
        using var tmp = new TempDir();
        const string src = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string dst = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        var folder = WriteFolder(tmp, "Sales.Dataflow", mashup: $"section Section1;\nshared Q1 = \"{src}\";\n");
        var fake = new Fake();
        var result = DataflowOps.Deploy(
            fake.Client, new WorkItem(new Target(WS), folder), "Sales", guidMap: new Dictionary<string, string> { [src] = dst });
        Assert.True(result.Ok);
        Assert.Contains("remapped 1 GUID(s)", result.Message, StringComparison.Ordinal);
        var mashup = fake.LastCreate!["definition"]!["parts"]!.AsArray().First(p => p!["path"]!.GetValue<string>() == "mashup.pq")!;
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(mashup["payload"]!.GetValue<string>()));
        Assert.Contains(dst, text, StringComparison.Ordinal);
        Assert.DoesNotContain(src, text, StringComparison.Ordinal);
        Assert.Contains(src, File.ReadAllText(Path.Combine(folder, "mashup.pq")), StringComparison.Ordinal);
    }

    [Fact]
    public void DeployPublishAfterCreateAndOverwrite()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "Sales.Dataflow");
        var created = DataflowOps.Deploy(fake.Client, new WorkItem(new Target(WS), folder), "Sales", publish: true);
        Assert.True(created.Ok, created.Message);
        Assert.EndsWith(" (published)", created.Message, StringComparison.Ordinal);
        var updated = DataflowOps.Deploy(fake.Client, new WorkItem(new Target(WS, DF), folder), publish: true);
        Assert.True(updated.Ok, updated.Message);
        Assert.Equal([Created, DF], fake.ApplyChanges);
    }

    [Fact]
    public void DeployPublishFailureKeepsDefinitionApplied()
    {
        using var tmp = new TempDir();
        var fake = new Fake(failApplyChanges: true);
        var result = DataflowOps.Deploy(fake.Client, new WorkItem(new Target(WS, DF), WriteFolder(tmp, "Sales.Dataflow")), publish: true);
        Assert.False(result.Ok);
        Assert.StartsWith("updated ", result.Message, StringComparison.Ordinal);
        Assert.Contains("\npublish (Apply Changes) failed: ", result.Message, StringComparison.Ordinal);
        Assert.NotNull(fake.LastUpdate);
    }

    [Fact]
    public void DeployWithoutPublishSkipsApplyChanges()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = DataflowOps.Deploy(fake.Client, new WorkItem(new Target(WS, DF), WriteFolder(tmp, "Sales.Dataflow")));
        Assert.DoesNotContain("(published)", result.Message, StringComparison.Ordinal);
        Assert.Empty(fake.ApplyChanges);
    }

    // --- compare (tests/test_dataflow_compare.py) ---

    [Fact]
    public void CompareIdenticalAndDiff()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[DF] = Definition(withPlatform: false);
        var same = DataflowOps.Compare(fake.Client, new WorkItem(new Target(WS, DF), WriteFolder(tmp, "Sales.Dataflow", withPlatform: false)));
        Assert.True(same.Ok && same.Identical, same.Error);
        Assert.Equal(string.Empty, same.DiffText);

        var folder = WriteFolder(tmp, "Other.Dataflow", mashup: "section Section1;\nshared Q2 = 2;\n", withPlatform: false);
        var diff = DataflowOps.Compare(fake.Client, new WorkItem(new Target(WS, DF), folder));
        Assert.True(diff.Ok && !diff.Identical);
        Assert.StartsWith($"--- remote:{WS}:{DF}\n+++ local:{folder}\n", diff.DiffText, StringComparison.Ordinal);
        Assert.Contains("-shared Q1 = 1;\n+shared Q2 = 2;\n", diff.DiffText, StringComparison.Ordinal);
        Assert.Equal($"remote Origin Flow in Dev (1111111)  vs  local `{folder}`", diff.Header);
    }

    [Fact]
    public void CompareOriginToTarget()
    {
        var fake = new Fake();
        fake.Definitions[Origin] = Definition("A", "section Section1;\nshared A = 1;\n");
        fake.Definitions[DF] = Definition("B", "section Section1;\nshared B = 2;\n");
        var result = DataflowOps.Compare(fake.Client, new WorkItem(new Target(WS, DF), null, new Target(WS, Origin)));
        Assert.True(result.Ok && !result.Identical);
        Assert.StartsWith($"--- target:{WS}:{DF}\n+++ origin:{WS}:{Origin}\n", result.DiffText, StringComparison.Ordinal);
    }

    [Fact]
    public void CompareMissingRemoteAndBadLocal()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions.Remove(DF);
        var missing = DataflowOps.Compare(fake.Client, new WorkItem(new Target(WS, DF), WriteFolder(tmp, "Sales.Dataflow")));
        Assert.False(missing.Ok);
        Assert.StartsWith("failed to fetch remote definition: ", missing.Error, StringComparison.Ordinal);

        var bad = DataflowOps.Compare(fake.Client, new WorkItem(new Target(WS, DF), tmp.Combine("Nope.Dataflow")));
        Assert.Equal($"Dataflow folder not found: {tmp.Combine("Nope.Dataflow")}", bad.Error);
        Assert.Empty(fake.Http.Requests.Where(r => r.Path.EndsWith("/getDefinition", StringComparison.Ordinal)).Skip(1));
    }

    // --- dry-run, sync and CLI ---

    [Fact]
    public void DryRunLocalAndRemote()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "Sales.Dataflow");
        using var scope = new ConsoleScope();
        var code = DataflowSync.RunDataflowCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [$"{WS}:{DF}"], OriginValues = [folder], DryRun = true, GetEnv = _ => null },
            publish: true,
            makeClient: () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("(Dataflow folder)", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target dataflow 'Origin Flow' (2222222) [deploy]", output, StringComparison.Ordinal);
        Assert.Contains("publish: would run Apply Changes after each successful deploy", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DryRunWrongType()
    {
        var results = FabricDryRun.Run(
            CommandMode.Download,
            [new WorkItem(new Target(WS, DF), null)],
            new MockHttp(_ => MockHttp.Respond(200, new JsonObject { ["displayName"] = "NB", ["type"] = "Notebook" })).Fabric(),
            hasTargets: true,
            hasFiles: false,
            hasOrigins: false,
            DataflowOps.Kind,
            _ => "x",
            _ => false,
            "dataflow");
        Assert.Contains(results, r => !r.Ok && r.Message.EndsWith("is type Notebook, expected Dataflow", StringComparison.Ordinal));
    }

    [Fact]
    public void PublishOutsideDeployIsUserError()
    {
        var fake = new Fake();
        using var scope = new ConsoleScope();
        var code = DataflowSync.RunDataflowCommand(
            new SyncRequest { Mode = CommandMode.Delete, TargetValues = [$"{WS}:{DF}"], Silent = true, GetEnv = _ => null },
            publish: true,
            makeClient: () => fake.Client);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("--publish / -p is only valid with deploy", scope.Err.Output, StringComparison.Ordinal);
        Assert.Empty(fake.Http.Requests);
    }

    [Fact]
    public void ConfirmCreateMentionsPublish()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "Sales.Dataflow");
        using var scope = new ConsoleScope("n\n");
        var code = DataflowSync.RunDataflowCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [WS], OriginValues = [folder], GetEnv = _ => null },
            publish: true,
            makeClient: () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains(
            $"About to create dataflow(s):\n  - 'Sales' in Dev (1111111) from `{Display.DisplayFormat.FormatLocalPath(folder)}`\n" +
            "Will publish (Apply Changes) after each successful deploy.\nAre you sure? [y/N]: ",
            output,
            StringComparison.Ordinal);
        Assert.Null(fake.LastCreate);
    }
}
