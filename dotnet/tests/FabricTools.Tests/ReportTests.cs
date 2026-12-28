using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Kinds.Report;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;

namespace FabricTools.Tests;

/// <summary>Report definition, ops, compare, dry-run and confirm (ports tests/test_report_*.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class ReportTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Report = "22222222-2222-2222-2222-222222222222";
    private const string ReportB = "33333333-3333-3333-3333-333333333333";
    private const string Origin = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string CreatedReport = "99999999-9999-9999-9999-999999999999";
    private const string CreatedModel = "88888888-8888-8888-8888-888888888888";
    private const string Model = "77777777-7777-7777-7777-777777777777";

    private static JsonObject Part(string path, string text) => new()
    {
        ["path"] = path,
        ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        ["payloadType"] = "InlineBase64",
    };

    private static string PbirConnection(string modelId = Model) =>
        "{\"version\": \"4.0\", \"datasetReference\": {\"byConnection\": {\"connectionString\": \"semanticmodelid=" + modelId + "\"}}}";

    private static string PbirPath(string relative = "../Sales.SemanticModel") =>
        "{\"version\": \"4.0\", \"datasetReference\": {\"byPath\": {\"path\": \"" + relative + "\"}}}";

    private static JsonObject ReportDefinitionJson(string body = "{\"version\": \"1.0\"}\n", string? pbir = null) => new()
    {
        ["format"] = "PBIR",
        ["parts"] = new JsonArray(Part("definition.pbir", pbir ?? PbirConnection()), Part("definition/report.json", body)),
    };

    private static JsonObject ModelDefinitionJson(string model = "model Sales\n") => new()
    {
        ["format"] = "TMDL",
        ["parts"] = new JsonArray(Part("definition.pbism", """{"version": "5.0"}"""), Part("definition/model.tmdl", model)),
    };

    private static string WriteReport(TempDir tmp, string relative, string? pbir = null, string body = "{\"version\": \"1.0\"}\n")
    {
        tmp.Write($"{relative}/definition.pbir", pbir ?? PbirConnection());
        tmp.Write($"{relative}/definition/report.json", body);
        return tmp.Combine(relative);
    }

    private static string WriteModel(TempDir tmp, string relative, string model = "model Sales\n")
    {
        tmp.Write($"{relative}/definition.pbism", """{"version": "5.0"}""");
        tmp.Write($"{relative}/definition/model.tmdl", model);
        return tmp.Combine(relative);
    }

    /// <summary>Fabric + Power BI fake (reports, semantic models, imports, export, workspace report list).</summary>
    private sealed class Fake
    {
        public Fake()
        {
            Http = new MockHttp(Handle);
            Client = Http.Fabric();
        }

        public Dictionary<string, JsonObject> Reports { get; } = new()
        {
            [Report] = ReportDefinitionJson(),
            [Origin] = ReportDefinitionJson("{\"origin\": true}\n"),
        };

        public Dictionary<string, JsonObject> Models { get; } = new() { [Model] = ModelDefinitionJson() };

        public string? DatasetId { get; set; } = Model;

        public List<string> Exports { get; } = [];

        public List<string?> CreatedTypes { get; } = [];

        public List<JsonNode?> Creates { get; } = [];

        public List<SeenRequest> Updates { get; } = [];

        public MockHttp Http { get; }

        public FabricClient Client { get; }

        public PowerBiClient PowerBi() => Http.PowerBi();

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (path.Contains("/v1.0/myorg/", StringComparison.Ordinal))
            {
                return HandlePowerBi(request, path);
            }

            if (request.Method == HttpMethod.Get && path.Contains("/items/", StringComparison.Ordinal))
            {
                var id = path.Split('/')[^1];
                return id == Model || id == CreatedModel
                    ? MockHttp.Respond(200, new JsonObject { ["id"] = id, ["displayName"] = "Sales", ["type"] = "SemanticModel" })
                    : MockHttp.Respond(200, new JsonObject { ["id"] = id, ["displayName"] = "FromOrigin", ["type"] = "Report" });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "Dev" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                var id = path.Split('/')[^2];
                var source = path.Contains("/reports/", StringComparison.Ordinal) ? Reports : Models;
                return MockHttp.Respond(200, new JsonObject { ["definition"] = source[id].DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/items", StringComparison.Ordinal))
            {
                var type = request.Json!["type"]!.GetValue<string>();
                CreatedTypes.Add(type);
                Creates.Add(request.Json);
                return MockHttp.Respond(201, new JsonObject { ["id"] = type == "SemanticModel" ? CreatedModel : CreatedReport, ["type"] = type });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                Updates.Add(request);
                return MockHttp.Respond(200);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private HttpResponseMessage HandlePowerBi(SeenRequest request, string path)
        {
            if (path.EndsWith("/Export", StringComparison.Ordinal))
            {
                var type = request.Query("downloadType")!;
                Exports.Add(type);
                return type == "IncludeModel"
                    ? MockHttp.Respond(400, new JsonObject { ["error"] = new JsonObject { ["code"] = "thin report" } })
                    : MockHttp.Bytes(200, Encoding.ASCII.GetBytes("PBIX-LIVE"));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/imports", StringComparison.Ordinal))
            {
                return MockHttp.Respond(202, new JsonObject { ["id"] = "import-1" });
            }

            if (path.EndsWith("/imports/import-1", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject
                {
                    ["id"] = "import-1",
                    ["importState"] = "Succeeded",
                    ["reports"] = new JsonArray(new JsonObject { ["id"] = CreatedReport }),
                    ["datasets"] = new JsonArray(new JsonObject { ["id"] = CreatedModel }),
                });
            }

            if (path.EndsWith($"/groups/{WS}/reports", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject
                {
                    ["value"] = new JsonArray(
                        new JsonObject { ["id"] = Report, ["name"] = "Sales", ["datasetId"] = Model },
                        new JsonObject { ["id"] = ReportB, ["name"] = "Shared", ["datasetId"] = Model }),
                });
            }

            if (path.Contains($"/groups/{WS}/reports/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["name"] = "Sales", ["datasetId"] = DatasetId });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static JsonObject DecodePbir(JsonNode? definition)
    {
        var part = definition!["parts"]!.AsArray().First(p => p!["path"]!.GetValue<string>() == "definition.pbir")!;
        return JsonNode.Parse(Convert.FromBase64String(part["payload"]!.GetValue<string>()))!.AsObject();
    }

    /// <summary>Spinner messages printed off-terminal inside a busy scope (the <c>n of m</c> and <c>checking</c> lines).</summary>
    private static List<string> StatusLines(ConsoleScope scope) =>
        [.. Echo.StripAnsi(scope.Err.Output).Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n')
            .Where(l => l.Contains(" · ", StringComparison.Ordinal) || l.Contains(": checking (", StringComparison.Ordinal))];

    // --- definition (tests/test_report_definition.py) ---

    [Fact]
    public void DisplayNameDetectAndValidate()
    {
        using var tmp = new TempDir();
        var folder = WriteReport(tmp, "Sales.Report");
        Assert.Equal("Sales", ReportDefinition.DisplayNameFromPath(folder));
        Assert.Equal("Thick", ReportDefinition.DisplayNameFromPath(tmp.Combine("Thick.pbix")));
        Assert.Equal(folder, ReportDefinition.ValidateLocal(folder));
        Assert.Equal(tmp.Combine("Sales.Report"), ReportDefinition.DetectPath(tmp.Combine("Sales")));
        Assert.Equal(tmp.Combine("x.pbix"), ReportDefinition.NormalizeDownloadPath(tmp.Combine("x.pbix")));
        Assert.StartsWith(
            "Unsupported report folder path",
            Assert.Throws<ReportDefinitionException>(() => ReportDefinition.DetectPath(tmp.Combine("x.pbix"))).Message,
            StringComparison.Ordinal);

        tmp.Write("Both.Report/definition.pbir", PbirConnection());
        tmp.Write("Both.Report/definition/report.json", "{}");
        tmp.Write("Both.Report/report.json", "{}");
        Assert.Contains("both", Assert.Throws<ReportDefinitionException>(() => ReportDefinition.ValidateLocal(tmp.Combine("Both.Report"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackUnpackRoundTripAndFormats()
    {
        using var tmp = new TempDir();
        var definition = ReportDefinition.PackDefinition(WriteReport(tmp, "Sales.Report"));
        Assert.Equal("PBIR", definition["format"]!.GetValue<string>());
        var output = ReportDefinition.UnpackDefinition(definition, tmp.Combine("Out.Report"));
        Assert.Equal("PBIR", ReportDefinition.DetectFormat(output));

        tmp.Write("Legacy.Report/definition.pbir", PbirConnection());
        tmp.Write("Legacy.Report/report.json", "{}");
        Assert.Equal("PBIR-Legacy", ReportDefinition.PackDefinition(tmp.Combine("Legacy.Report"))["format"]!.GetValue<string>());
    }

    [Fact]
    public void ParseAndRewritePbir()
    {
        var connection = ReportDefinition.ParseDatasetReference(JsonNode.Parse(PbirConnection())!.AsObject());
        Assert.Equal(new DatasetReference("byConnection", ConnectionString: $"semanticmodelid={Model}", SemanticModelId: Model), connection);
        var byPath = ReportDefinition.ParseDatasetReference(JsonNode.Parse(PbirPath())!.AsObject());
        Assert.Equal(new DatasetReference("byPath", ByPath: "../Sales.SemanticModel"), byPath);
        var legacyId = ReportDefinition.ParseDatasetReference(
            JsonNode.Parse("""{"datasetReference": {"byConnection": {"connectionString": null, "pbiServiceModelId": " m1 "}}}""")!.AsObject());
        Assert.Equal("m1", legacyId.SemanticModelId);
        Assert.Equal("none", ReportDefinition.ParseDatasetReference(new JsonObject()).Kind);

        var rewritten = ReportDefinition.RewriteToByConnection(JsonNode.Parse(PbirPath())!.AsObject(), CreatedModel);
        Assert.Equal($"semanticmodelid={CreatedModel}", rewritten["datasetReference"]!["byConnection"]!["connectionString"]!.GetValue<string>());
        Assert.Equal("4.0", rewritten["version"]!.GetValue<string>());
        var back = ReportDefinition.RewriteToByPath(rewritten, "..\\Sales.SemanticModel");
        Assert.Equal("../Sales.SemanticModel", back["datasetReference"]!["byPath"]!["path"]!.GetValue<string>());
    }

    [Fact]
    public void ResolveLocalJoinByPathSiblingAndErrors()
    {
        using var tmp = new TempDir();
        var model = WriteModel(tmp, "Sales.SemanticModel");
        var byPath = ReportDefinition.ResolveLocalJoin(WriteReport(tmp, "Sales.Report", PbirPath()));
        Assert.Equal(Path.GetFullPath(model), byPath.ModelPath);

        var sibling = ReportDefinition.ResolveLocalJoin(WriteReport(tmp, "Sales2.Report"));
        Assert.Null(sibling.ModelPath);
        WriteModel(tmp, "Sales2.SemanticModel");
        Assert.Equal(tmp.Combine("Sales2.SemanticModel"), ReportDefinition.ResolveLocalJoin(tmp.Combine("Sales2.Report")).ModelPath);

        var missing = WriteReport(tmp, "Missing.Report", PbirPath("../Nope.SemanticModel"));
        Assert.StartsWith(
            "report byPath '../Nope.SemanticModel' is not a packable semantic model: ",
            Assert.Throws<ReportDefinitionException>(() => ReportDefinition.ResolveLocalJoin(missing)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PackWithPbirOverrideAndAlignedDiff()
    {
        using var tmp = new TempDir();
        WriteModel(tmp, "Sales.SemanticModel");
        var folder = WriteReport(tmp, "Sales.Report", PbirPath());
        var pbir = ReportDefinition.RewriteToByConnection(ReportDefinition.LoadPbir(folder), Model);
        var definition = ReportDefinition.PackDefinition(folder, pbir);
        Assert.Equal(Model, ReportDefinition.ParseDatasetReference(DecodePbir(definition)).SemanticModelId);

        var remote = ReportDefinition.PartPayloads(ReportDefinitionJson());
        var aligned = ReportDefinition.AlignLocalBindForDiff(ReportDefinition.FolderPayloads(folder), remote);
        Assert.Equal(ReportDefinition.PayloadsToDiffText(remote), ReportDefinition.PayloadsToDiffText(aligned));
    }

    [Fact]
    public void DiffTextMatchesPython()
    {
        foreach (var node in Golden.Load("report/diff_cases.json")["texts"]!.AsArray())
        {
            Assert.Equal(node!["text"]!.GetValue<string>(), ReportDefinition.DefinitionToDiffText(node["definition"]!.AsObject()));
        }
    }

    // --- ops (tests/test_report_ops.py) ---

    [Fact]
    public void DownloadExcludeModelKeepsConnectionAndWritesPbip()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = ReportOps.Download(fake.Client, new WorkItem(new Target(WS, Report), tmp.Combine("Sales.Report")), excludeModel: true, powerBi: fake.PowerBi());
        Assert.True(result.Ok, result.Message);
        Assert.Null(result.SemanticModelId);
        Assert.True(File.Exists(tmp.Combine("Sales.Report/definition/report.json")));
        Assert.True(ReportDefinition.LoadPbir(tmp.Combine("Sales.Report"))["datasetReference"]!["byConnection"] is not null);
        Assert.True(File.Exists(tmp.Combine("Sales.pbip")));
        Assert.False(Directory.Exists(tmp.Combine("Sales.SemanticModel")));
    }

    [Fact]
    public void DownloadJoinedRebindsToLocalModel()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var dest = tmp.Combine("Sales.Report");
        var result = ReportOps.Download(fake.Client, new WorkItem(new Target(WS, Report), dest), silent: true, powerBi: fake.PowerBi());
        Assert.True(result.Ok, result.Message);
        Assert.Equal(Model, result.SemanticModelId);
        Assert.True(File.Exists(tmp.Combine("Sales.SemanticModel/definition/model.tmdl")));
        var lines = result.Message.Split('\n');
        Assert.StartsWith("downloaded report FromOrigin (2222222) -> ", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("downloaded joined semantic model Sales (7777777) -> ", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("wrote Power BI Desktop shortcut ", lines[2], StringComparison.Ordinal);
        Assert.DoesNotContain(WS, result.Message, StringComparison.Ordinal);

        Assert.Equal("""{"byPath":{"path":"../Sales.SemanticModel"}}""", ReportDefinition.LoadPbir(dest)["datasetReference"]!.ToJsonString());
        var pbipText = File.ReadAllText(tmp.Combine("Sales.pbip"));
        Assert.Contains(Environment.NewLine, pbipText, StringComparison.Ordinal);
        var pbip = JsonNode.Parse(pbipText)!;
        Assert.Equal("""[{"report":{"path":"Sales.Report"}}]""", pbip["artifacts"]!.ToJsonString());
        Assert.Equal("1.0", pbip["version"]!.GetValue<string>());
        Assert.Contains("pbipProperties", pbip["$schema"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadIntoFolderKeepsModelAndShortcutTogether()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        using var scope = new ConsoleScope();
        var code = ReportSync.RunReportCommand(
            new SyncRequest
            {
                Mode = CommandMode.Download,
                OriginValues = [$"{WS}:{Report}"],
                TargetValues = [tmp.Combine("out") + "\\"],
                Silent = true,
                GetEnv = _ => null,
            },
            makeClient: () => fake.Client,
            makePowerBi: fake.PowerBi);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.True(File.Exists(tmp.Combine("out/FromOrigin.Report/definition.pbir")));
        Assert.True(File.Exists(tmp.Combine("out/FromOrigin.SemanticModel/definition/model.tmdl")));
        Assert.True(File.Exists(tmp.Combine("out/FromOrigin.pbip")));
    }

    [Fact]
    public void DownloadUnboundNotesModelNotIncluded()
    {
        using var tmp = new TempDir();
        var fake = new Fake { DatasetId = null };
        fake.Reports[Report] = ReportDefinitionJson(pbir: """{"version": "4.0"}""");
        var result = ReportOps.Download(fake.Client, new WorkItem(new Target(WS, Report), tmp.Combine("Sales.Report")), silent: true, powerBi: fake.PowerBi());
        Assert.True(result.Ok, result.Message);
        Assert.Contains(
            "\nreport downloaded; semantic model not included (thin/live-connect or unbound — use semantic-model download if needed)\n",
            result.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadJoinedWarnsBeforeModelStep()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        using var scope = new ConsoleScope();
        using (ActivityStatus.Busy("report: downloading"))
        {
            var result = ReportOps.Download(
                fake.Client, new WorkItem(new Target(WS, Report), tmp.Combine("Sales.Report")), powerBi: fake.PowerBi(), progress: new BatchProgress(1));
            Assert.True(result.Ok, result.Message);
        }

        var err = Echo.StripAnsi(scope.Err.Output);
        var warn = err.IndexOf("Also downloading connected semantic model Sales (7777777). Use", StringComparison.Ordinal);
        var report = err.IndexOf("1 of 2 · report: downloading (FromOrigin)…", StringComparison.Ordinal);
        var model = err.IndexOf("2 of 2 · semantic-model: downloading (Sales)…", StringComparison.Ordinal);
        Assert.True(warn >= 0 && warn < report && report < model, err);
        Assert.DoesNotContain(Model, err, StringComparison.Ordinal);
    }

    [Fact]
    public void DeployCreateReportOnly()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = ReportOps.Deploy(fake.Client, new WorkItem(new Target(WS), WriteReport(tmp, "Sales.Report")), "Sales", excludeModel: true);
        Assert.True(result.Ok, result.Message);
        Assert.Equal(CreatedReport, result.ItemId);
        Assert.Equal(["Report"], fake.CreatedTypes);
        Assert.StartsWith("created report Sales (9999999) from ", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeployJoinedCreateRewritesToByConnection()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        WriteModel(tmp, "Sales.SemanticModel");
        var result = ReportOps.Deploy(fake.Client, new WorkItem(new Target(WS), WriteReport(tmp, "Sales.Report", PbirPath())), "Sales");
        Assert.True(result.Ok, result.Message);
        Assert.Equal(CreatedReport, result.ItemId);
        Assert.Equal(CreatedModel, result.SemanticModelId);
        Assert.Equal(["SemanticModel", "Report"], fake.CreatedTypes);
        Assert.Equal(
            "created semantic model Sales (8888888)\ncreated report Sales (9999999) bound to semantic model 8888888",
            result.Message);
        Assert.Equal(CreatedModel, ReportDefinition.ParseDatasetReference(DecodePbir(fake.Creates[1]!["definition"])).SemanticModelId);
    }

    [Fact]
    public void DeployRejectsExcludeModelJoinAndUnresolvedByPath()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        WriteModel(tmp, "Sales.SemanticModel");
        var joined = ReportOps.Deploy(fake.Client, new WorkItem(new Target(WS), WriteReport(tmp, "Sales.Report", PbirPath())), excludeModel: true);
        Assert.False(joined.Ok);
        Assert.Contains("--exclude-model", joined.Message, StringComparison.Ordinal);

        var stillByPath = ReportOps.Deploy(fake.Client, new WorkItem(new Target(WS), WriteReport(tmp, "Other.Report", PbirPath("../Other.SemanticModel"))));
        Assert.False(stillByPath.Ok);
        Assert.StartsWith("deploy source failed: report byPath '../Other.SemanticModel'", stillByPath.Message, StringComparison.Ordinal);
        Assert.Empty(fake.CreatedTypes);
    }

    [Fact]
    public void DeployPbixCreateAndExcludeModelError()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var pbix = tmp.Write("Sales.pbix", "pbix-bytes");
        var excludeModel = ReportOps.Deploy(fake.Client, new WorkItem(new Target(WS), pbix), excludeModel: true, powerBi: fake.PowerBi());
        Assert.False(excludeModel.Ok);
        Assert.Contains(".pbix", excludeModel.Message, StringComparison.Ordinal);

        var result = ReportOps.Deploy(fake.Client, new WorkItem(new Target(WS), pbix), "Sales", powerBi: fake.PowerBi());
        Assert.True(result.Ok, result.Message);
        Assert.Equal(CreatedReport, result.ItemId);
        Assert.Equal(CreatedModel, result.SemanticModelId);
        var import = Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/imports", StringComparison.Ordinal));
        Assert.Equal("Sales.pbix", import.Query("datasetDisplayName"));
        Assert.Equal("Abort", import.Query("nameConflict"));
    }

    [Fact]
    public void DownloadPbixFallsBackToLiveConnect()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var dest = tmp.Combine("Sales.pbix");
        var result = ReportOps.Download(fake.Client, new WorkItem(new Target(WS, Report), dest), powerBi: fake.PowerBi());
        Assert.True(result.Ok, result.Message);
        Assert.Equal("PBIX-LIVE", File.ReadAllText(dest));
        Assert.Equal(["IncludeModel", "LiveConnect"], fake.Exports);
        Assert.Contains("thin/live-connect", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteLeavesModel()
    {
        var fake = new Fake();
        var result = ReportOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS, Report), null)])[0];
        Assert.Equal("deleted report FromOrigin (2222222) (semantic model left intact if any)", result.Message);
        Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Delete && r.Path.EndsWith($"/reports/{Report}", StringComparison.Ordinal));
    }

    [Fact]
    public void DownloadBatchStatusJoined()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        const string ModelB = CreatedModel;
        fake.Reports[ReportB] = ReportDefinitionJson(pbir: PbirConnection(ModelB));
        fake.Models[ModelB] = ModelDefinitionJson();
        using var scope = new ConsoleScope();
        using (ActivityStatus.Busy("report: downloading"))
        {
            ReportOps.RunDownloadBatch(
                fake.Client,
                [new WorkItem(new Target(WS, Report), tmp.Combine("A.Report")), new WorkItem(new Target(WS, ReportB), tmp.Combine("B.Report"))],
                silent: true,
                powerBi: fake.PowerBi());
        }

        Assert.Equal(
            [
                "report: checking (FromOrigin)…",
                "1 of 3 · report: downloading (FromOrigin)…",
                "2 of 3 · semantic-model: downloading (Sales)…",
                "report: checking (FromOrigin)…",
                "3 of 4 · report: downloading (FromOrigin)…",
                "4 of 4 · semantic-model: downloading (Sales)…",
            ],
            StatusLines(scope));
    }

    [Fact]
    public void DeployBatchStatusJoinedCreateAndOverwrite()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        WriteModel(tmp, "Sales.SemanticModel");
        var report = WriteReport(tmp, "Sales.Report", PbirPath());
        using (var scope = new ConsoleScope())
        {
            using (ActivityStatus.Busy("report: deploying"))
            {
                ReportOps.RunDeployBatch(fake.Client, [new WorkItem(new Target(WS), report)], ["Sales"]);
            }

            Assert.Equal(["1 of 2 · semantic-model: creating (Sales)…", "2 of 2 · report: creating (Sales)…"], StatusLines(scope));
        }

        using (var scope = new ConsoleScope())
        {
            using (ActivityStatus.Busy("report: deploying"))
            {
                var result = ReportOps.RunDeployBatch(fake.Client, [new WorkItem(new Target(WS, Report), report)], semanticModelIds: [Model])[0];
                Assert.Equal(
                    "updated semantic model Sales (7777777)\nupdated report FromOrigin (2222222) bound to semantic model 7777777", result.Message);
            }

            Assert.Equal(["1 of 2 · semantic-model: deploying (Sales)…", "2 of 2 · report: deploying (FromOrigin)…"], StatusLines(scope));
        }
    }

    // --- compare (tests/test_report_compare.py) ---

    [Fact]
    public void CompareIdenticalDiffPbixAndOrigin()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var same = ReportCompare.Compare(fake.Client, new WorkItem(new Target(WS, Report), WriteReport(tmp, "Same.Report")), excludeModel: true);
        Assert.True(Assert.Single(same) is { Ok: true, Identical: true });

        var diff = ReportCompare.Compare(
            fake.Client, new WorkItem(new Target(WS, Report), WriteReport(tmp, "Diff.Report", body: "{\"version\": \"2.0\"}")), excludeModel: true);
        Assert.Contains("-  \"version\": \"1.0\"\n+  \"version\": \"2.0\"\n", Assert.Single(diff).DiffText, StringComparison.Ordinal);

        var pbix = ReportCompare.Compare(fake.Client, new WorkItem(new Target(WS, Report), tmp.Combine("x.pbix")));
        Assert.Equal("compare does not support .pbix (use a *.Report folder or remote --origin)", Assert.Single(pbix).Error);

        var origin = ReportCompare.Compare(fake.Client, new WorkItem(new Target(WS, Report), null, new Target(WS, Origin)), excludeModel: true);
        Assert.True(Assert.Single(origin) is { Ok: true, Identical: false });
    }

    [Fact]
    public void CompareJoinedFileIncludesModel()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        WriteModel(tmp, "Sales.SemanticModel");
        var folder = WriteReport(tmp, "Sales.Report", PbirPath());
        var results = ReportCompare.Compare(fake.Client, new WorkItem(new Target(WS, Report), folder), silent: true, powerBi: fake.PowerBi());
        Assert.Equal(2, results.Count);
        Assert.True(results[0].Identical, results[0].DiffText);
        Assert.True(results[1].Identical, results[1].DiffText);

        File.WriteAllText(tmp.Combine("Sales.SemanticModel/definition/model.tmdl"), "model Changed\n");
        var changed = ReportCompare.Compare(fake.Client, new WorkItem(new Target(WS, Report), folder), silent: true, powerBi: fake.PowerBi());
        Assert.False(changed[1].Identical);
        Assert.Contains("+model Changed", changed[1].DiffText, StringComparison.Ordinal);

        var excludeModel = ReportCompare.Compare(fake.Client, new WorkItem(new Target(WS, Report), folder), excludeModel: true);
        Assert.Single(excludeModel);
    }

    [Fact]
    public void CompareJoinedUnboundNotesMessage()
    {
        using var tmp = new TempDir();
        var fake = new Fake { DatasetId = null };
        fake.Reports[Report] = ReportDefinitionJson(pbir: """{"version": "4.0"}""");
        WriteModel(tmp, "Sales.SemanticModel");
        var results = ReportCompare.Compare(
            fake.Client, new WorkItem(new Target(WS, Report), WriteReport(tmp, "Sales.Report", """{"version": "4.0"}""")), silent: true, powerBi: fake.PowerBi());
        var message = Assert.Single(Assert.Single(results).Messages!);
        Assert.EndsWith(
            "; semantic model not compared (thin/live-connect or unbound — use semantic-model compare if needed)", message, StringComparison.Ordinal);
    }

    [Fact]
    public void CompareJoinedOriginComparesBothModels()
    {
        var fake = new Fake();
        fake.Reports[Origin] = ReportDefinitionJson(pbir: PbirConnection(CreatedModel));
        fake.Models[CreatedModel] = ModelDefinitionJson("model Origin\n");
        var results = ReportCompare.Compare(fake.Client, new WorkItem(new Target(WS, Report), null, new Target(WS, Origin)), silent: true, powerBi: fake.PowerBi());
        Assert.Equal(2, results.Count);
        Assert.StartsWith($"--- target:{WS}:{Model}\n+++ origin:{WS}:{CreatedModel}\n", results[1].DiffText, StringComparison.Ordinal);
    }

    [Fact]
    public void CompareBatchStatusJoined()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        WriteModel(tmp, "Sales.SemanticModel");
        var folder = WriteReport(tmp, "Sales.Report", PbirPath());
        using var scope = new ConsoleScope();
        using (ActivityStatus.Busy("report: checking"))
        {
            ReportCompare.RunCompareBatch(fake.Client, [new WorkItem(new Target(WS, Report), folder)], silent: true, powerBi: fake.PowerBi());
        }

        Assert.Equal(
            ["1 of 2 · report: comparing (FromOrigin)…", "2 of 2 · semantic-model: comparing (Sales)…"],
            StatusLines(scope).Where(l => l.Contains(" · ", StringComparison.Ordinal)));
    }

    // --- sync: dry-run, flags, confirm, manifest ---

    [Fact]
    public void DryRunPbixAndFolder()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteReport(tmp, "Sales.Report");
        using var scope = new ConsoleScope();
        var code = ReportSync.RunReportCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [$"{WS}:{Report}"], OriginValues = [folder], DryRun = true, GetEnv = _ => null },
            makeClient: () => fake.Client,
            makePowerBi: fake.PowerBi);
        Assert.Equal(ExitCodes.Ok, code);
        var output = Echo.StripAnsi(scope.Out.Output);
        Assert.Contains("(Report folder)", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target report 'FromOrigin' (2222222) [deploy]", output, StringComparison.Ordinal);

        var missing = tmp.Combine("Gone.pbix");
        var fresh = new Fake();
        code = ReportSync.RunReportCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [WS], OriginValues = [missing], DryRun = true, GetEnv = _ => null },
            makeClient: () => fresh.Client,
            makePowerBi: fresh.PowerBi);
        Assert.NotEqual(ExitCodes.Ok, code);
        // The panel wraps at a point that depends on the length of the temp path.
        var all = string.Join(' ', Clean(scope.Err.Output).Split([' ', '\n', '│'], StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("local fail: ", all, StringComparison.Ordinal);
        Assert.Contains("— file not found", all, StringComparison.Ordinal);
    }

    [Fact]
    public void IndependentRejectedOnDelete()
    {
        var fake = new Fake();
        using var scope = new ConsoleScope();
        var code = ReportSync.RunReportCommand(
            new SyncRequest { Mode = CommandMode.Delete, TargetValues = [$"{WS}:{Report}"], Silent = true, GetEnv = _ => null },
            excludeModel: true,
            makeClient: () => fake.Client,
            makePowerBi: fake.PowerBi);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("--exclude-model / -e is not used on report delete", Echo.StripAnsi(scope.Err.Output), StringComparison.Ordinal);
    }

    [Fact]
    public void DeployCreateEchoesSemanticModelIdAndWritesManifest()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        WriteModel(tmp, "Sales.SemanticModel");
        var folder = WriteReport(tmp, "Sales.Report", PbirPath());
        using var scope = new ConsoleScope();
        var code = ReportSync.RunReportCommand(
            new SyncRequest
            {
                Mode = CommandMode.Deploy,
                TargetValues = [WS],
                OriginValues = [folder],
                Silent = true,
                Manifest = tmp.Combine("rep"),
                GetEnv = _ => null,
            },
            makeClient: () => fake.Client,
            makePowerBi: fake.PowerBi);
        Assert.Equal(ExitCodes.Ok, code);
        var output = Echo.StripAnsi(scope.Out.Output);
        Assert.Contains($"GUID: {WS}:{CreatedReport}\nsemanticModelId: {CreatedModel}", output.Replace("\r", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        var entry = Manifests.Manifest.Load(tmp.Combine("rep.ftdep")).Entries[0];
        Assert.Equal(CreatedReport, entry.ItemId);
        Assert.Equal(CreatedModel, entry.SemanticModelId);
    }

    [Fact]
    public void ConfirmCreateOverwriteAndDelete()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var model = WriteModel(tmp, "Sales.SemanticModel");
        var folder = WriteReport(tmp, "Sales.Report", PbirPath());
        using (var scope = new ConsoleScope("n\n"))
        {
            Assert.Throws<ConfirmationAbortedException>(() => ReportConfirm.ConfirmDeploy(
                fake.Client, fake.PowerBi, [new WorkItem(new Target(WS), folder)], false, joinModelPaths: [model], getEnv: _ => null));
            Assert.Contains(
                $"About to create report(s):\n  - report 'Sales' in Dev (1111111) from {Display.DisplayFormat.FormatLocalPath(folder)}\n"
                + $"    + joined semantic model 'Sales.SemanticModel' ({Display.DisplayFormat.FormatLocalPath(model)})\nAre you sure? [y/N]: ",
                Clean(scope.Out.Output),
                StringComparison.Ordinal);
        }

        using (var scope = new ConsoleScope("n\n"))
        {
            Assert.Throws<ConfirmationAbortedException>(() => ReportConfirm.ConfirmDeploy(
                fake.Client, fake.PowerBi, [new WorkItem(new Target(WS, Report), folder)], false, joinModelPaths: [model], getEnv: _ => null));
            Assert.Contains(
                "About to overwrite remote report(s):\nDeploy/overwrite: report \"FromOrigin\" (2222222) in Dev (1111111)\n"
                + "  also updates semantic model 7777777\n  affects: report \"Shared\" (3333333)\nAre you sure? [y/N]: ",
                Clean(scope.Out.Output),
                StringComparison.Ordinal);
        }

        using (var scope = new ConsoleScope("n\n"))
        {
            fake.DatasetId = null;
            Assert.Throws<ConfirmationAbortedException>(() => ReportConfirm.ConfirmDelete(
                fake.Client, fake.PowerBi, [new WorkItem(new Target(WS, Report), null)], false, getEnv: _ => null));
            Assert.Contains(
                "About to delete report(s).\nDeleting a report leaves its semantic model intact:\n"
                + "Delete: report \"FromOrigin\" (2222222) in Dev (1111111)\n  (bound semantic model unknown / unbound)\nAre you sure? [y/N]: ",
                Clean(scope.Out.Output),
                StringComparison.Ordinal);
        }

        using (var scope = new ConsoleScope("n\n"))
        {
            fake.DatasetId = Model;
            Assert.Throws<ConfirmationAbortedException>(() => ReportConfirm.ConfirmDelete(
                fake.Client, fake.PowerBi, [new WorkItem(new Target(WS, Report), null)], false, getEnv: _ => null));
            Assert.Contains("  leaves semantic model \"Sales\" (7777777)\n", Clean(scope.Out.Output), StringComparison.Ordinal);
        }
    }

    private static string Clean(string output) => Echo.StripAnsi(output).Replace("\r", string.Empty, StringComparison.Ordinal);
}
