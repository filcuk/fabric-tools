using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Kinds.SemanticModel;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;

namespace FabricTools.Tests;

/// <summary>Semantic model definition, ops, compare, dry-run and confirm (ports tests/test_semantic_model_*.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class SemanticModelTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Sm = "22222222-2222-2222-2222-222222222222";
    private const string Report = "33333333-3333-3333-3333-333333333333";
    private const string OtherReport = "44444444-4444-4444-4444-444444444444";
    private const string Origin = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Created = "99999999-9999-9999-9999-999999999999";
    private const string Pbism = """{"version": "5.0"}""";

    private static JsonObject Part(string path, string text) => new()
    {
        ["path"] = path,
        ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        ["payloadType"] = "InlineBase64",
    };

    private static JsonObject Definition(string model = "model Sales\n") => new()
    {
        ["format"] = "TMDL",
        ["parts"] = new JsonArray(Part("definition.pbism", Pbism), Part("definition/model.tmdl", model)),
    };

    private static string WriteTmdl(TempDir tmp, string relative, string model = "model Sales\n", bool withPlatform = false)
    {
        tmp.Write($"{relative}/definition.pbism", Pbism);
        tmp.Write($"{relative}/definition/model.tmdl", model);
        tmp.Write($"{relative}/definition/tables/product.tmdl", "table Product\n");
        if (withPlatform)
        {
            tmp.Write($"{relative}/.platform", """{"metadata": {"type": "SemanticModel", "displayName": "Sales"}}""");
        }

        return tmp.Combine(relative);
    }

    /// <summary>Fabric + Power BI fake: getDefinition per item, create, updateDefinition, delete, workspace reports.</summary>
    private sealed class Fake
    {
        public Fake()
        {
            Http = new MockHttp(Handle);
            Client = Http.Fabric();
        }

        public Dictionary<string, JsonObject> Definitions { get; } = new() { [Sm] = Definition(), [Origin] = Definition("model Origin\n") };

        public bool ReportsFail { get; set; }

        public MockHttp Http { get; }

        public FabricClient Client { get; }

        public JsonNode? LastCreate { get; private set; }

        public SeenRequest? LastUpdate { get; private set; }

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (path.EndsWith($"/groups/{WS}/reports", StringComparison.Ordinal))
            {
                return ReportsFail
                    ? MockHttp.Respond(403, new JsonObject { ["error"] = new JsonObject { ["code"] = "Forbidden" } })
                    : MockHttp.Respond(200, new JsonObject
                    {
                        ["value"] = new JsonArray(
                            new JsonObject { ["id"] = Report, ["name"] = "Sales Report", ["datasetId"] = Sm },
                            new JsonObject { ["id"] = OtherReport, ["name"] = "Other", ["datasetId"] = Origin }),
                    });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/items/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["displayName"] = "Sales", ["type"] = "SemanticModel" });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "Dev" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/semanticModels/", path, StringComparison.Ordinal);
                return MockHttp.Respond(200, new JsonObject { ["definition"] = Definitions[path.Split('/')[^2]].DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/items", StringComparison.Ordinal))
            {
                LastCreate = request.Json;
                return MockHttp.Respond(201, new JsonObject { ["id"] = Created, ["type"] = "SemanticModel" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                LastUpdate = request;
                return MockHttp.Respond(200);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    // --- definition (tests/test_semantic_model_definition.py) ---

    [Fact]
    public void DetectAndDisplayName()
    {
        using var tmp = new TempDir();
        var folder = tmp.Combine("Sales.SemanticModel");
        Directory.CreateDirectory(folder);
        Assert.Equal(folder, SemanticModelDefinition.DetectPath(folder));
        Assert.Equal("Sales", SemanticModelDefinition.DisplayNameFromPath(folder));
        Assert.Equal("other", SemanticModelDefinition.DisplayNameFromPath(tmp.Combine("other.semanticmodel")));
        var plain = WriteTmdl(tmp, "plain-folder");
        Assert.Equal(plain, SemanticModelDefinition.DetectPath(plain));
        Assert.Equal(plain, SemanticModelDefinition.ValidateLocal(plain));
        tmp.Write("notes.txt", "nope");
        Assert.Equal(tmp.Combine("notes.txt.SemanticModel"), SemanticModelDefinition.DetectPath(tmp.Combine("notes.txt")));
        Assert.Equal(tmp.Combine("SalesModel.SemanticModel"), SemanticModelDefinition.DetectPath(tmp.Combine("SalesModel")));
    }

    [Fact]
    public void PackUnpackTmdlRoundTrip()
    {
        using var tmp = new TempDir();
        var definition = SemanticModelDefinition.PackDefinition(WriteTmdl(tmp, "Sales.SemanticModel", withPlatform: true));
        Assert.Equal("TMDL", definition["format"]!.GetValue<string>());
        var paths = definition["parts"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()).ToList();
        Assert.Equal([".platform", "definition.pbism", "definition/model.tmdl", "definition/tables/product.tmdl"], paths);
        Assert.True(SemanticModelDefinition.DefinitionHasPlatform(definition));
        var output = SemanticModelDefinition.UnpackDefinition(definition, tmp.Combine("Out.SemanticModel"));
        Assert.Equal("TMDL", SemanticModelDefinition.DetectFormat(output));
        Assert.Equal("table Product\n", File.ReadAllText(Path.Combine(output, "definition", "tables", "product.tmdl")));
    }

    [Fact]
    public void TmslFormat()
    {
        using var tmp = new TempDir();
        tmp.Write("Sales.SemanticModel/definition.pbism", Pbism);
        tmp.Write("Sales.SemanticModel/model.bim", """{"compatibilityLevel": 1702, "model": {}}""");
        Assert.Equal("TMSL", SemanticModelDefinition.DetectFormat(tmp.Combine("Sales.SemanticModel")));
        Assert.Equal("TMSL", SemanticModelDefinition.PackDefinition(tmp.Combine("Sales.SemanticModel"))["format"]!.GetValue<string>());
    }

    [Fact]
    public void ValidateRejectsBadFolders()
    {
        using var tmp = new TempDir();
        var both = WriteTmdl(tmp, "Both.SemanticModel");
        tmp.Write("Both.SemanticModel/model.bim", "{}");
        Assert.Contains("both", Assert.Throws<SemanticModelDefinitionException>(() => SemanticModelDefinition.ValidateLocal(both)).Message, StringComparison.Ordinal);

        tmp.Write("Neither.SemanticModel/definition.pbism", Pbism);
        Assert.StartsWith(
            "semantic model folder needs 'definition/' (TMDL) or 'model.bim' (TMSL): ",
            Assert.Throws<SemanticModelDefinitionException>(() => SemanticModelDefinition.ValidateLocal(tmp.Combine("Neither.SemanticModel"))).Message,
            StringComparison.Ordinal);

        tmp.Write("List.SemanticModel/definition.pbism", "[]");
        Assert.StartsWith(
            "definition.pbism must be a JSON object: ",
            Assert.Throws<SemanticModelDefinitionException>(() => SemanticModelDefinition.ValidateLocal(tmp.Combine("List.SemanticModel"))).Message,
            StringComparison.Ordinal);

        Directory.CreateDirectory(tmp.Combine("Empty.SemanticModel"));
        Assert.StartsWith(
            "Semantic model folder is missing 'definition.pbism': ",
            Assert.Throws<SemanticModelDefinitionException>(() => SemanticModelDefinition.ValidateLocal(tmp.Combine("Empty.SemanticModel"))).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DiffTextStableAndMatchesPython()
    {
        using var tmp = new TempDir();
        var folder = WriteTmdl(tmp, "Sales.SemanticModel");
        var text = SemanticModelDefinition.FolderToDiffText(folder);
        Assert.Contains("=== definition/model.tmdl ===", text, StringComparison.Ordinal);
        Assert.Equal(text, SemanticModelDefinition.DefinitionToDiffText(SemanticModelDefinition.PackDefinition(folder)));

        foreach (var node in Golden.Load("semantic_model/diff_cases.json")["texts"]!.AsArray())
        {
            Assert.Equal(node!["text"]!.GetValue<string>(), SemanticModelDefinition.DefinitionToDiffText(node["definition"]!.AsObject()));
        }
    }

    [Fact]
    public void DiffTextRejectsInvalidUtf8()
    {
        var definition = new JsonObject
        {
            ["parts"] = new JsonArray(new JsonObject { ["path"] = "x.tmdl", ["payload"] = Convert.ToBase64String([0xff, 0xfe]), ["payloadType"] = "InlineBase64" }),
        };
        Assert.StartsWith(
            "Invalid UTF-8 in part 'x.tmdl'",
            Assert.Throws<SemanticModelDefinitionException>(() => SemanticModelDefinition.DefinitionToDiffText(definition)).Message,
            StringComparison.Ordinal);
    }

    // --- ops (tests/test_semantic_model_ops.py) ---

    [Fact]
    public void DownloadWritesFolder()
    {
        using var tmp = new TempDir();
        var result = SemanticModelOps.Download(new Fake().Client, new WorkItem(new Target(WS, Sm), tmp.Combine("Sales")));
        Assert.True(result.Ok, result.Message);
        Assert.True(File.Exists(tmp.Combine("Sales.SemanticModel/definition/model.tmdl")));
    }

    [Fact]
    public void DeployCreateOverwriteAndOrigin()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteTmdl(tmp, "Sales.SemanticModel");
        var created = SemanticModelOps.Deploy(fake.Client, new WorkItem(new Target(WS), folder), "Sales");
        Assert.True(created.Ok, created.Message);
        Assert.Equal(Created, created.ItemId);
        Assert.Equal("SemanticModel", fake.LastCreate!["type"]!.GetValue<string>());
        Assert.Equal("TMDL", fake.LastCreate["definition"]!["format"]!.GetValue<string>());

        Assert.True(SemanticModelOps.Deploy(fake.Client, new WorkItem(new Target(WS, Sm), folder)).Ok);
        Assert.Equal(string.Empty, fake.LastUpdate!.Uri.Query);
        Assert.True(SemanticModelOps.Deploy(fake.Client, new WorkItem(new Target(WS, Sm), WriteTmdl(tmp, "P.SemanticModel", withPlatform: true))).Ok);
        Assert.Equal("?updateMetadata=true", fake.LastUpdate!.Uri.Query);

        var fromOrigin = SemanticModelOps.Deploy(fake.Client, new WorkItem(new Target(WS), null, new Target(WS, Origin)));
        Assert.Equal("created Sales (9999999) from origin Sales (aaaaaaa)", fromOrigin.Message);
    }

    [Fact]
    public void DeleteUsesSemanticModelsEndpoint()
    {
        var fake = new Fake();
        Assert.True(SemanticModelOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS, Sm), null)])[0].Ok);
        Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Delete && r.Path.EndsWith($"/{WS}/semanticModels/{Sm}", StringComparison.Ordinal));
    }

    // --- compare (tests/test_semantic_model_compare.py) ---

    [Fact]
    public void CompareIdenticalDiffAndOrigin()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[Sm] = SemanticModelDefinition.PackDefinition(WriteTmdl(tmp, "Same.SemanticModel"));
        var same = SemanticModelOps.Compare(fake.Client, new WorkItem(new Target(WS, Sm), tmp.Combine("Same.SemanticModel")));
        Assert.True(same.Ok && same.Identical, same.Error);

        fake.Definitions[Sm] = Definition("model Remote\n");
        var diff = SemanticModelOps.Compare(fake.Client, new WorkItem(new Target(WS, Sm), WriteTmdl(tmp, "Local.SemanticModel", "model Local\n")));
        Assert.True(diff.Ok && !diff.Identical);
        Assert.Contains("-model Remote\n+model Local\n", diff.DiffText, StringComparison.Ordinal);

        var origin = SemanticModelOps.Compare(fake.Client, new WorkItem(new Target(WS, Sm), null, new Target(WS, Origin)));
        Assert.True(origin.Ok && !origin.Identical);
        Assert.StartsWith($"--- target:{WS}:{Sm}\n+++ origin:{WS}:{Origin}\n", origin.DiffText, StringComparison.Ordinal);
    }

    // --- dry-run, flags and confirm ---

    [Fact]
    public void DryRunLocalAndRemote()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteTmdl(tmp, "Sales.SemanticModel");
        using var scope = new ConsoleScope();
        var code = SemanticModelSync.RunSemanticModelCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [$"{WS}:{Sm}"], OriginValues = [folder], DryRun = true, GetEnv = _ => null },
            makeClient: () => fake.Client,
            makePowerBi: fake.Http.PowerBi);
        var output = Ui.Echo.StripAnsi(scope.Out.Output);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("(SemanticModel folder)", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target semantic-model 'Sales' (2222222) [deploy]", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ExcludeReportOnlyOnDeployAndPbixRejected()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        using var scope = new ConsoleScope();
        var code = SemanticModelSync.RunSemanticModelCommand(
            new SyncRequest { Mode = CommandMode.Delete, TargetValues = [$"{WS}:{Sm}"], Silent = true, GetEnv = _ => null },
            excludeReport: true,
            makeClient: () => fake.Client);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("--exclude-report / -e is only valid on semantic-model deploy", Ui.Echo.StripAnsi(scope.Err.Output), StringComparison.Ordinal);

        var pbix = tmp.Write("Sales.pbix", "x");
        code = SemanticModelSync.RunSemanticModelCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [WS], OriginValues = [pbix], Silent = true, GetEnv = _ => null },
            makeClient: () => fake.Client);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("semantic-model deploy from .pbix is not supported yet", Ui.Echo.StripAnsi(scope.Err.Output), StringComparison.Ordinal);
        Assert.Null(fake.LastCreate);
    }

    [Fact]
    public void ConfirmCreateAndOverwriteListBoundReports()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteTmdl(tmp, "Sales.SemanticModel");
        using (var scope = new ConsoleScope("n\n"))
        {
            Assert.Throws<Ui.ConfirmationAbortedException>(() => SemanticModelConfirm.ConfirmDeploy(
                fake.Client, fake.Http.PowerBi, [new WorkItem(new Target(WS), folder)], silent: false, getEnv: _ => null));
            Assert.Contains(
                $"About to create semantic model(s):\n  - 'Sales' in Dev (1111111) from {Display.DisplayFormat.FormatLocalPath(folder)}\nAre you sure? [y/N]: ",
                Clean(scope.Out.Output),
                StringComparison.Ordinal);
        }

        using (var scope = new ConsoleScope("n\n"))
        {
            Assert.Throws<Ui.ConfirmationAbortedException>(() => SemanticModelConfirm.ConfirmDeploy(
                fake.Client, fake.Http.PowerBi, [new WorkItem(new Target(WS, Sm), folder)], silent: false, getEnv: _ => null));
            Assert.Contains(
                "About to overwrite remote semantic model(s).\nOther reports bound to these models may be affected:\n"
                + "Deploy/overwrite: semantic model \"Sales\" (2222222) in Dev (1111111)\n  affects: report \"Sales Report\" (3333333)\nAre you sure? [y/N]: ",
                Clean(scope.Out.Output),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ConfirmDeleteListsDependentsOrNote()
    {
        var fake = new Fake();
        WorkItem[] items = [new(new Target(WS, Sm), null), new(new Target(WS, Created), null)];
        using (var scope = new ConsoleScope("n\n"))
        {
            Assert.Throws<Ui.ConfirmationAbortedException>(() => SemanticModelConfirm.ConfirmDelete(fake.Client, fake.Http.PowerBi, items, silent: false, getEnv: _ => null));
            Assert.Contains(
                "About to delete semantic model(s).\nFabric deletes upstream models and destroys dependent reports:\n"
                + "Delete: semantic model \"Sales\" (2222222) in Dev (1111111)\n  also deletes: report \"Sales Report\" (3333333)\n"
                + "Delete: semantic model \"Sales\" (9999999) in Dev (1111111)\n  (no dependent reports found in this workspace)\nAre you sure? [y/N]: ",
                Clean(scope.Out.Output),
                StringComparison.Ordinal);
        }

        fake.ReportsFail = true;
        using (var scope = new ConsoleScope("n\n"))
        {
            Assert.Throws<Ui.ConfirmationAbortedException>(() => SemanticModelConfirm.ConfirmDelete(fake.Client, fake.Http.PowerBi, items[..1], silent: false, getEnv: _ => null));
            Assert.Contains("\n  (could not list dependent reports: ", Clean(scope.Out.Output), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ConfirmDownloadOverwriteLine()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteTmdl(tmp, "Sales.SemanticModel");
        using var scope = new ConsoleScope("n\n");
        Assert.Throws<Ui.ConfirmationAbortedException>(() => SemanticModelConfirm.ConfirmDownloadOverwrites(
            fake.Client, [new WorkItem(new Target(WS, Sm), folder)], silent: false, getEnv: _ => null));
        Assert.Contains(
            $"About to overwrite local path(s):\n  - {Display.DisplayFormat.FormatLocalPath(folder)}  (from Sales (2222222, type=SemanticModel) in Dev (1111111))\n",
            Clean(scope.Out.Output),
            StringComparison.Ordinal);
    }

    private static string Clean(string output) => Ui.Echo.StripAnsi(output).Replace("\r", string.Empty, StringComparison.Ordinal);
}
