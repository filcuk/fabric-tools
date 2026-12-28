using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Kinds.DataflowGen1;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;

namespace FabricTools.Tests;

/// <summary>Dataflow Gen1 definition, ops, compare, dry-run and confirm (ports tests/test_dataflow_gen1_*.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class DataflowGen1Tests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Flow = "22222222-2222-2222-2222-222222222222";
    private const string Origin = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Created = "99999999-9999-9999-9999-999999999999";
    private const string Model = """{"name": "Sales", "entities": [{"name": "Query1", "partitions": [{"name": "p"}]}]}""";

    private static string Clean(string output) => Echo.StripAnsi(output).Replace("\r", string.Empty, StringComparison.Ordinal);

    /// <summary>Error panel text without borders and wrapping.</summary>
    private static string Unwrapped(ConsoleScope scope) =>
        string.Join(' ', Clean(scope.Err.Output).Split([' ', '\n', '│'], StringSplitOptions.RemoveEmptyEntries));

    private sealed class Fake
    {
        public Fake()
        {
            Http = new MockHttp(Handle);
            Client = Http.PowerBi();
        }

        public Dictionary<string, string> Models { get; } = new()
        {
            [Flow] = Model,
            [Origin] = """{"name": "OriginFlow", "entities": [{"name": "Q"}]}""",
        };

        /// <summary>Dataflow id in the finished import; null for an import without dataflows.</summary>
        public string? ImportedId { get; set; } = Created;

        public MockHttp Http { get; }

        public PowerBiClient Client { get; }

        public List<SeenRequest> Imports => [.. Http.Requests.Where(r => r.Method == HttpMethod.Post)];

        public List<string> Deleted => [.. Http.Requests.Where(r => r.Method == HttpMethod.Delete).Select(r => r.Path.Split('/')[^1])];

        public int DefinitionReads(string id) =>
            Http.Requests.Count(r => r.Method == HttpMethod.Get && r.Path.EndsWith("/dataflows/" + id, StringComparison.Ordinal));

        public int Run(SyncRequest request) => DataflowGen1Sync.RunDataflowGen1Command(request, Http.PowerBi);

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var last = request.Path.Split('/')[^1];
            if (request.Method == HttpMethod.Post)
            {
                return MockHttp.Respond(202, new JsonObject { ["id"] = "imp-1" });
            }

            if (last == "imp-1")
            {
                var flows = ImportedId is null ? new JsonArray() : new JsonArray(new JsonObject { ["objectId"] = ImportedId });
                return MockHttp.Respond(200, new JsonObject { ["id"] = "imp-1", ["importState"] = "Succeeded", ["dataflows"] = flows });
            }

            if (last == "dataflows")
            {
                var rows = Models.Select(m => (JsonNode)new JsonObject { ["objectId"] = m.Key, ["name"] = JsonNode.Parse(m.Value)!["name"]!.DeepClone() });
                return MockHttp.Respond(200, new JsonObject { ["value"] = new JsonArray([.. rows]) });
            }

            if (last == WS)
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = WS, ["name"] = "Dev" });
            }

            if (!Models.TryGetValue(last, out var model))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : MockHttp.Respond(200, JsonNode.Parse(model));
        }
    }

    private static SyncRequest Deploy(string target, string origin, bool dryRun = false, string? manifest = null, IReadOnlyList<string?>? names = null) => new()
    {
        Mode = CommandMode.Deploy,
        TargetValues = [target],
        OriginValues = [origin],
        Names = names,
        Manifest = manifest,
        Silent = true,
        DryRun = dryRun,
        GetEnv = _ => null,
    };

    // --- definition ---

    [Fact]
    public void ModelTextAndErrors_MatchPython()
    {
        using var tmp = new TempDir();
        foreach (var node in Golden.Load("dataflow_gen1/model_cases.json")["cases"]!.AsArray())
        {
            var c = node!.AsObject();
            var data = JsonNode.Parse(c["json"]!.GetValue<string>());
            if (c["error"] is { } error)
            {
                Assert.Equal(
                    error.GetValue<string>(),
                    Assert.Throws<DataflowGen1DefinitionException>(() => DataflowGen1Definition.ValidateModel(data, "x")).Message);
                continue;
            }

            var model = DataflowGen1Definition.ValidateModel(data);
            var written = DataflowGen1Definition.WriteModel(model, tmp.Combine("sub", "out"));
            Assert.Equal(tmp.Combine("sub", "out.json"), written);
            Assert.Equal(c["file"]!.GetValue<string>().Replace("\n", Environment.NewLine, StringComparison.Ordinal), File.ReadAllText(written));
            string Import(string? name) => Encoding.UTF8.GetString(DataflowGen1Definition.ToBytes(DataflowGen1Definition.PrepareForImport(model, name)));
            Assert.Equal(c["import"]!.GetValue<string>(), Import(null));
            Assert.Equal(c["renamed"]!.GetValue<string>(), Import(" New "));
            Assert.Equal(c["diff"]!.GetValue<string>(), DataflowGen1Definition.ToDiffText(model));
        }
    }

    [Fact]
    public void LoadModelReportsBadFiles()
    {
        using var tmp = new TempDir();
        string Error(string path) => Assert.Throws<DataflowGen1DefinitionException>(() => DataflowGen1Definition.LoadModel(path)).Message;
        Assert.StartsWith("model file not found: ", Error(tmp.Combine("gone")), StringComparison.Ordinal);
        Assert.StartsWith("invalid JSON in ", Error(tmp.Write("bad.json", "{nope")), StringComparison.Ordinal);
        File.WriteAllBytes(tmp.Combine("latin.json"), [0xff, 0x7b]);
        Assert.StartsWith("cannot read model file ", Error(tmp.Combine("latin.json")), StringComparison.Ordinal);
        Assert.Equal("Sales", DataflowGen1Definition.LoadModel(tmp.Write("bom.json", "\ufeff" + Model))["name"]!.GetValue<string>());
        Assert.Equal("Orders.JSON", DataflowGen1Definition.EnsureModelPath("Orders.JSON"));
    }

    // --- ops ---

    [Fact]
    public void DownloadWritesModelWithPartitions()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var dest = tmp.Combine("out.json");
        var result = DataflowGen1Ops.Download(fake.Client, new WorkItem(new Target(WS, Flow), dest));
        Assert.Equal($"downloaded Sales (2222222) -> {DisplayFormat.FormatLocalPath(dest)}", result.Message);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Model), JsonNode.Parse(File.ReadAllText(dest))));
    }

    [Fact]
    public void CreateFromFileStripsPartitions()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var item = new WorkItem(new Target(WS), tmp.Write("model.json", Model));
        var result = DataflowGen1Ops.Deploy(fake.Client, item, "Renamed");
        Assert.Equal((true, Created), (result.Ok, result.ItemId));
        Assert.StartsWith("created Renamed (9999999) from ", result.Message, StringComparison.Ordinal);
        Assert.Equal(("Abort", "model.json"), (fake.Imports[0].Query("nameConflict"), fake.Imports[0].Query("datasetDisplayName")));
        Assert.Contains("""{"name":"Renamed","entities":[{"name":"Query1"}]}""", fake.Imports[0].Body, StringComparison.Ordinal);

        var blank = DataflowGen1Ops.Deploy(fake.Client, item, "  ");
        Assert.Equal("create failed in workspace 1111111: display name must be non-empty", blank.Message);
        Assert.Single(fake.Imports);
    }

    [Fact]
    public void CreateWithoutImportedDataflowFindsIdByUniqueName()
    {
        using var tmp = new TempDir();
        var fake = new Fake { ImportedId = null };
        var item = new WorkItem(new Target(WS), tmp.Write("model.json", Model));
        Assert.Equal(Flow, DataflowGen1Ops.Deploy(fake.Client, item).ItemId);
        fake.Models[Created] = Model;
        var ambiguous = DataflowGen1Ops.Deploy(fake.Client, item);
        Assert.True(ambiguous.Ok);
        Assert.Null(ambiguous.ItemId);
        Assert.EndsWith("(id unknown — check workspace)", ambiguous.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OverwriteIsRejected()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var file = tmp.Write("model.json", Model);
        var result = DataflowGen1Ops.Deploy(fake.Client, new WorkItem(new Target(WS, Flow), file));
        Assert.False(result.Ok);
        Assert.Contains("create only (got artifact target 2222222", result.Message, StringComparison.Ordinal);

        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.User, fake.Run(Deploy($"{WS}:{Flow}", file)));
        Assert.Contains("dataflow-gen1 deploy supports create only", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(fake.Http.Requests);
    }

    [Fact]
    public void DeployBatchReadsOriginOnce()
    {
        var fake = new Fake();
        var item = new WorkItem(new Target(WS), null, new Target(WS, Origin));
        using var scope = new ConsoleScope();
        using (ActivityStatus.Busy("dataflow-gen1: deploying…"))
        {
            Assert.All(DataflowGen1Ops.RunDeployBatch(fake.Client, [item, item], ["New", string.Empty]), r => Assert.True(r.Ok, r.Message));
        }

        Assert.Equal(1, fake.DefinitionReads(Origin));
        Assert.Contains("\"name\":\"New\"", fake.Imports[0].Body, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"OriginFlow\"", fake.Imports[1].Body, StringComparison.Ordinal);
        Assert.Equal(
            ["1 of 2 · dataflow-gen1: creating (New)…", "2 of 2 · dataflow-gen1: creating…"],
            Clean(scope.Err.Output).Split('\n').Where(l => l.Contains(" of 2 · ", StringComparison.Ordinal)));
    }

    // --- compare ---

    [Fact]
    public void CompareIgnoresPartitionsAndReportsDiff()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var path = tmp.Write("model.json", """{"entities": [{"name": "Query1"}], "name": "Sales"}""");
        var item = new WorkItem(new Target(WS, Flow), path);
        var same = PowerBiCompare.Compare(fake.Client, DataflowGen1Ops.Kind, item);
        Assert.True(same.Ok && same.Identical, same.Error ?? same.DiffText);
        Assert.Equal($"remote Sales in Dev  vs  local `{path}`", same.Header);

        var changed = PowerBiCompare.Compare(fake.Client, DataflowGen1Ops.Kind, item with { File = null, Origin = new Target(WS, Origin) });
        Assert.False(changed.Identical);
        Assert.Equal("origin OriginFlow in Dev  vs  target Sales in Dev", changed.Header);
        Assert.Contains("-  \"name\": \"Sales\"\n+  \"name\": \"OriginFlow\"\n", changed.DiffText, StringComparison.Ordinal);
    }

    // --- sync ---

    [Fact]
    public void OriginDeployKeepsNameWithoutNameFlag()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, fake.Run(Deploy(WS, $"{WS}:{Origin}", manifest: tmp.Combine("flows"))));
        Assert.Contains("\"name\":\"OriginFlow\"", Assert.Single(fake.Imports).Body, StringComparison.Ordinal);
        var output = Clean(scope.Out.Output);
        Assert.Contains("created OriginFlow (9999999) from origin OriginFlow (aaaaaaa)\n", output, StringComparison.Ordinal);
        Assert.Contains($"GUID: {WS}:{Created}\n", output, StringComparison.Ordinal);
        Assert.Equal(Created, Manifest.Load(tmp.Combine("flows.ftdep")).Entries[0].ItemId);
    }

    [Fact]
    public void DeployUsesNameInsideFileAndRejectsBadFileBeforeSignIn()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, fake.Run(Deploy(WS, tmp.Write("other.json", Model))));
        Assert.Contains("created Sales (9999999)", Clean(scope.Out.Output), StringComparison.Ordinal);

        var requests = fake.Http.Requests.Count;
        Assert.Equal(ExitCodes.User, fake.Run(Deploy(WS, tmp.Write("bad.json", "{}"))));
        Assert.Contains("missing non-empty string 'name'", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Equal(requests, fake.Http.Requests.Count);
    }

    [Fact]
    public void DryRunChecksFileAndRemotes()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, fake.Run(Deploy(WS, tmp.Write("a.json", Model), dryRun: true)));
        Assert.Equal(ExitCodes.Ok, fake.Run(Deploy(WS, $"{WS}:{Origin}", dryRun: true)));
        var output = Clean(scope.Out.Output);
        Assert.Contains("a.json (model.json)\nremote ok: workspace 'Dev' (1111111)\n", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: origin dataflow-gen1 'OriginFlow' (aaaaaaa) [deploy]\n", output, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.User, fake.Run(Deploy(WS, $"{WS}:{Created}", dryRun: true)));
        Assert.Contains("remote fail: origin 9999999 — ", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(fake.Imports);
    }

    [Fact]
    public void DownloadDryRunAcceptsMissingFile()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, fake.Run(new SyncRequest
        {
            Mode = CommandMode.Download,
            OriginValues = [$"{WS}:{Flow}"],
            TargetValues = [tmp.Combine("Sales")],
            DryRun = true,
            GetEnv = _ => null,
        }));
        Assert.Contains("Sales.json (will be created)", Clean(scope.Out.Output), StringComparison.Ordinal);
        Assert.False(File.Exists(tmp.Combine("Sales.json")));
    }

    [Fact]
    public void WildcardWorksForDeleteButNotDeploy()
    {
        var fake = new Fake();
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.User, fake.Run(Deploy(WS, $"{WS}:*")));
        Assert.Contains("does not support workspace:*", Unwrapped(scope), StringComparison.Ordinal);
        var code = fake.Run(new SyncRequest { Mode = CommandMode.Delete, TargetValues = [$"{WS}:*"], NameFilter = "origin", Silent = true, GetEnv = _ => null });
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal([Origin], fake.Deleted);
        Assert.Contains("deleted OriginFlow (aaaaaaa)", Clean(scope.Out.Output), StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadPathsAndPrompts()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var remote = new Target(WS, Flow);
        Assert.Equal("Sales.json", PowerBiConfirm.ResolveDownloadFiles(fake.Client, DataflowGen1Ops.Kind, [new WorkItem(remote, null)])[0].File);
        Assert.Equal("Orders.json", PowerBiConfirm.ResolveDownloadFiles(fake.Client, DataflowGen1Ops.Kind, [new WorkItem(remote, "Orders")])[0].File);

        using (var scope = new ConsoleScope("n\n"))
        {
            Assert.Throws<ConfirmationAbortedException>(() => PowerBiConfirm.ConfirmDeploy(
                fake.Client, DataflowGen1Ops.Kind, [new WorkItem(new Target(WS), null, remote)], false, [string.Empty], _ => null));
            Assert.Contains(
                "About to create dataflow-gen1 item(s):\n"
                + "  - 'Sales (2222222)' in Dev (1111111) from origin Sales (2222222) in Dev (1111111)\nAre you sure? [y/N]: ",
                Clean(scope.Out.Output),
                StringComparison.Ordinal);
        }

        using (var scope = new ConsoleScope("n\n"))
        {
            Assert.Throws<ConfirmationAbortedException>(() => PowerBiConfirm.ConfirmDelete(
                fake.Client, DataflowGen1Ops.Kind, [new WorkItem(remote, null)], false, _ => null));
            Assert.Contains(
                "About to delete remote dataflow-gen1 item(s):\n  - Sales (2222222) in Dev (1111111)\nAre you sure? [y/N]: ",
                Clean(scope.Out.Output),
                StringComparison.Ordinal);
        }
    }
}
