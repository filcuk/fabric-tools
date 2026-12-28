using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Kinds.Notebook;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Tests;

/// <summary>Ports of <c>tests/test_definition.py</c>, <c>tests/test_cells.py</c> and the ops cases of <c>tests/test_ops.py</c>.</summary>
public class NotebookTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string WS2 = "44444444-4444-4444-4444-444444444444";
    private const string OriginItem = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string TargetItem = "22222222-2222-2222-2222-222222222222";
    private const string CreatedId = "99999999-9999-9999-9999-999999999999";

    private static JsonObject Nb(JsonArray? cells = null, JsonObject? metadata = null) => new()
    {
        ["nbformat"] = 4,
        ["nbformat_minor"] = 5,
        ["cells"] = cells ?? [],
        ["metadata"] = metadata ?? [],
    };

    private static JsonObject Cell(string source, JsonArray? outputs = null) => new()
    {
        ["cell_type"] = "code",
        ["metadata"] = new JsonObject(),
        ["source"] = new JsonArray(source),
        ["outputs"] = outputs ?? [],
    };

    private static JsonObject Decode(JsonNode? definition) =>
        JsonNode.Parse(Convert.FromBase64String(definition!["parts"]![0]!["payload"]!.GetValue<string>()))!.AsObject();

    /// <summary>Fabric fake mirroring the pytest <c>FakeClient</c>.</summary>
    private sealed class FakeFabric
    {
        public FakeFabric(JsonArray? remoteCells = null, JsonObject? remoteMetadata = null, Dictionary<string, JsonObject>? definitionsByItem = null)
        {
            RemoteCells = remoteCells ?? [];
            RemoteMetadata = remoteMetadata ?? new JsonObject { ["remote"] = true };
            DefinitionsByItem = definitionsByItem ?? [];
            Http = new MockHttp(Handle);
            Client = Http.Fabric();
        }

        public JsonArray RemoteCells { get; }

        public JsonObject RemoteMetadata { get; }

        public Dictionary<string, JsonObject> DefinitionsByItem { get; }

        public MockHttp Http { get; }

        public Clients.FabricClient Client { get; }

        public JsonNode? LastUpdate { get; private set; }

        public IEnumerable<SeenRequest> Calls(string suffix) => Http.Requests.Where(r => r.Path.EndsWith(suffix, StringComparison.Ordinal));

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (request.Method == HttpMethod.Get && path.Contains("/items/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["displayName"] = "Origin NB", ["type"] = "Notebook" });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "WS" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                var itemId = path.Split('/')[^2];
                var nb = DefinitionsByItem.TryGetValue(itemId, out var known)
                    ? known
                    : Nb((JsonArray)RemoteCells.DeepClone(), (JsonObject)RemoteMetadata.DeepClone());
                var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(nb.ToJsonString()));
                return MockHttp.Respond(200, new JsonObject
                {
                    ["definition"] = new JsonObject
                    {
                        ["format"] = "ipynb",
                        ["parts"] = new JsonArray(new JsonObject { ["path"] = NotebookDefinition.IpynbPartPath, ["payload"] = payload, ["payloadType"] = "InlineBase64" }),
                    },
                });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/items", StringComparison.Ordinal))
            {
                return MockHttp.Respond(201, new JsonObject { ["id"] = CreatedId, ["type"] = "Notebook", ["displayName"] = "Demo" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                LastUpdate = request.Json;
                return MockHttp.Respond(200);
            }

            if (request.Method == HttpMethod.Delete && path.Contains("/notebooks/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200);
            }

            throw new InvalidOperationException($"Unexpected call {request.Method} {path}");
        }
    }

    // ---- definition ----

    [Fact]
    public void PackUnpack_Ipynb()
    {
        using var tmp = new TempDir();
        var src = tmp.Write("demo.ipynb", Nb().ToJsonString());
        Assert.Equal(NotebookFormat.Ipynb, NotebookDefinition.ValidateLocalNotebook(src));
        var definition = NotebookDefinition.PackDefinition(src);
        Assert.Equal("ipynb", definition["format"]!.GetValue<string>());
        Assert.Single(definition["parts"]!.AsArray());

        var output = tmp.Combine("out.ipynb");
        NotebookDefinition.UnpackDefinition(definition, output);
        Assert.Equal(4, JsonNode.Parse(File.ReadAllText(output))!["nbformat"]!.GetValue<int>());
    }

    [Fact]
    public void PackIpynb_UsesPythonJsonDumpsBytes()
    {
        var nb = JsonNode.Parse("""{"nbformat":4,"nbformat_minor":4,"metadata":{"x":1.50,"y":1E5,"z":"é"},"cells":[]}""")!.AsObject();
        var raw = Encoding.UTF8.GetString(Convert.FromBase64String(NotebookDefinition.PackIpynbObject(nb)["parts"]![0]!["payload"]!.GetValue<string>()));
        Assert.Equal("""{"nbformat": 4, "nbformat_minor": 4, "metadata": {"x": 1.5, "y": 100000.0, "z": "é"}, "cells": []}""", raw);
    }

    [Fact]
    public void PackUnpack_FabricGit()
    {
        using var tmp = new TempDir();
        tmp.Write("MyNote.Notebook/notebook-content.py", "# hello\n");
        tmp.Write("MyNote.Notebook/.platform", "{\"version\":\"2.0\"}");
        tmp.Write("MyNote.Notebook/notebook-settings.json", "{}");
        var folder = tmp.Combine("MyNote.Notebook");

        Assert.Equal("MyNote", NotebookDefinition.DisplayNameFromPath(folder));
        var definition = NotebookDefinition.PackDefinition(folder);
        Assert.Equal("fabricGitSource", definition["format"]!.GetValue<string>());
        Assert.True(NotebookDefinition.DefinitionHasPlatform(definition));
        Assert.Equal(["notebook-content.py", ".platform", "notebook-settings.json"], definition["parts"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()));

        var output = tmp.Combine("Restored.Notebook");
        NotebookDefinition.UnpackDefinition(definition, output);
        Assert.Equal("# hello\n", File.ReadAllText(Path.Combine(output, "notebook-content.py")));
        Assert.True(File.Exists(Path.Combine(output, ".platform")));
    }

    [Fact]
    public void FabricGit_MissingPlatformOrContent()
    {
        using var tmp = new TempDir();
        tmp.Write("Bad.Notebook/notebook-content.py", "x=1\n");
        Assert.Contains(".platform", Assert.Throws<NotebookDefinitionException>(() => NotebookDefinition.ValidateLocalNotebook(tmp.Combine("Bad.Notebook"))).Message, StringComparison.Ordinal);

        tmp.Write("Empty.Notebook/.platform", "{}");
        Assert.Contains("missing a content file", Assert.Throws<NotebookDefinitionException>(() => NotebookDefinition.ValidateLocalNotebook(tmp.Combine("Empty.Notebook"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejects_UnsupportedPath()
    {
        using var tmp = new TempDir();
        var path = tmp.Write("notes.txt", "nope");
        Assert.Contains("Notebook file not found", Assert.Throws<NotebookDefinitionException>(() => NotebookDefinition.ValidateLocalNotebook(path)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ETL", "ETL.ipynb")]
    [InlineData("ETL.ipynb", "ETL.ipynb")]
    [InlineData("ETL.IPYNB", "ETL.IPYNB")]
    [InlineData("ETL.Notebook", "ETL.Notebook")]
    [InlineData("etl.notebook", "etl.notebook")]
    [InlineData("a.b", "a.b.ipynb")]
    public void EnsureNotebookPath_AppendsForStems(string input, string expected) =>
        Assert.Equal(expected, NotebookDefinition.EnsureNotebookPath(input));

    [Fact]
    public void MergeRemoteDependencies_FillsOmittedKeys()
    {
        var local = Nb(metadata: new JsonObject { ["kernelspec"] = new JsonObject { ["name"] = "python3" } });
        var remote = Nb(metadata: JsonNode.Parse("""{"dependencies":{"lakehouse":{"default_lakehouse":"lh-id","known_lakehouses":[{"id":"lh-id"}]},"environment":{"environmentId":"env-id"}}}""")!.AsObject());
        var (merged, preserved) = NotebookDefinition.MergeRemoteDependencies(local, remote);
        Assert.Equal(["lakehouse", "environment"], preserved);
        Assert.Equal("python3", merged["metadata"]!["kernelspec"]!["name"]!.GetValue<string>());
        Assert.Equal("lh-id", merged["metadata"]!["dependencies"]!["lakehouse"]!["default_lakehouse"]!.GetValue<string>());
        Assert.Equal("env-id", merged["metadata"]!["dependencies"]!["environment"]!["environmentId"]!.GetValue<string>());
        Assert.False(local["metadata"]!.AsObject().ContainsKey("dependencies"));
    }

    [Fact]
    public void MergeRemoteDependencies_KeepsExplicitLocal_AndNoopWithoutRemote()
    {
        var local = Nb(metadata: JsonNode.Parse("""{"dependencies":{"lakehouse":{},"environment":{"environmentId":"local"}}}""")!.AsObject());
        var remote = Nb(metadata: JsonNode.Parse("""{"dependencies":{"lakehouse":{"default_lakehouse":"lh-id"},"environment":{"environmentId":"remote"}}}""")!.AsObject());
        var (merged, preserved) = NotebookDefinition.MergeRemoteDependencies(local, remote);
        Assert.Empty(preserved);
        Assert.Empty(merged["metadata"]!["dependencies"]!["lakehouse"]!.AsObject());
        Assert.Equal("local", merged["metadata"]!["dependencies"]!["environment"]!["environmentId"]!.GetValue<string>());

        var plain = Nb();
        var (same, none) = NotebookDefinition.MergeRemoteDependencies(plain, Nb());
        Assert.Empty(none);
        Assert.True(JsonNode.DeepEquals(plain, same));
    }

    [Fact]
    public void StripPreservedDependencies_RemovesEmptyDependencies()
    {
        var nb = Nb(metadata: JsonNode.Parse("""{"dependencies":{"lakehouse":{"a":1},"environment":{}}}""")!.AsObject());
        var stripped = NotebookDefinition.StripPreservedDependencies(nb);
        Assert.False(stripped["metadata"]!.AsObject().ContainsKey("dependencies"));
        Assert.True(nb["metadata"]!.AsObject().ContainsKey("dependencies"));
    }

    [Fact]
    public void Normalize_AddsMissingCellIds_AndRepairsDuplicates()
    {
        var nb = Nb(new JsonArray(Cell("print(1)\n"), Cell("x"), Cell("y")));
        nb["cells"]![1]!["id"] = "dup";
        nb["cells"]![2]!["id"] = "dup";
        var normalized = NotebookDefinition.NormalizeIpynb(nb);
        Assert.Matches("^[0-9a-f]{8}$", normalized["cells"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("dup", normalized["cells"]![1]!["id"]!.GetValue<string>());
        Assert.NotEqual("dup", normalized["cells"]![2]!["id"]!.GetValue<string>());
        Assert.False(nb["cells"]![0]!.AsObject().ContainsKey("id"));

        var old = JsonNode.Parse("""{"nbformat":4,"nbformat_minor":4,"cells":[{"cell_type":"code","source":[]}]}""")!.AsObject();
        Assert.False(NotebookDefinition.NormalizeIpynb(old)["cells"]![0]!.AsObject().ContainsKey("id"));
    }

    [Fact]
    public void ReadIpynb_NormalizesCellIds_AndToleratesBom()
    {
        using var tmp = new TempDir();
        var path = tmp.Combine("noid.ipynb");
        File.WriteAllText(path, """{"nbformat":4,"nbformat_minor":5,"metadata":{},"cells":[{"cell_type":"markdown","source":["# hi\n"],"metadata":{}}]}""", new UTF8Encoding(true));
        Assert.False(string.IsNullOrEmpty(NotebookDefinition.ReadIpynb(path)["cells"]![0]!["id"]!.GetValue<string>()));

        var bad = tmp.Write("bad.ipynb", "{\"metadata\":{}}");
        Assert.Equal($"Invalid .ipynb file '{bad}': missing cells", Assert.Throws<NotebookDefinitionException>(() => NotebookDefinition.ReadIpynb(bad)).Message);
    }

    // ---- cells ----

    [Fact]
    public void ParseCellIndices_CommaRepeatableAndErrors()
    {
        Assert.Equal([1, 3, 5], NotebookCells.ParseCellIndices(["1,3", "5", "3"]));
        Assert.Null(NotebookCells.ParseCellIndices(null));
        Assert.Contains("1-based", Assert.Throws<CellSelectionException>(() => NotebookCells.ParseCellIndices(["0,1"])).Message, StringComparison.Ordinal);
        Assert.Contains("positive integer", Assert.Throws<CellSelectionException>(() => NotebookCells.ParseCellIndices(["1,a"])).Message, StringComparison.Ordinal);
        Assert.Equal("--cells requires at least one cell index", Assert.Throws<CellSelectionException>(() => NotebookCells.ParseCellIndices([" , "])).Message);
    }

    [Fact]
    public void MergeCells_ReplacesWholeCells()
    {
        var remote = Nb(new JsonArray(Cell("r1"), Cell("r2"), Cell("r3")));
        var local = Nb(new JsonArray(Cell("l1", new JsonArray(new JsonObject { ["output_type"] = "stream" })), Cell("l2"), Cell("l3")));
        var merged = NotebookCells.MergeNotebookCells(remote, local, [1, 3]);
        Assert.Equal("l1", merged["cells"]![0]!["source"]![0]!.GetValue<string>());
        Assert.Single(merged["cells"]![0]!["outputs"]!.AsArray());
        Assert.Equal("r2", merged["cells"]![1]!["source"]![0]!.GetValue<string>());
        Assert.Equal("l3", merged["cells"]![2]!["source"]![0]!.GetValue<string>());

        var exc = Assert.Throws<CellSelectionException>(() => NotebookCells.MergeNotebookCells(Nb(new JsonArray(Cell("r1"))), Nb(new JsonArray(Cell("l1"), Cell("l2"))), [1, 2]));
        Assert.Equal("remote notebook has 1 cell(s); missing index(es): 2", exc.Message);
    }

    [Fact]
    public void ValidateCellsUsage_Rules()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("a.ipynb", Nb().ToJsonString());
        Assert.Contains("exactly one", Assert.Throws<ParseException>(() => NotebookCells.ValidateCellsUsage(CommandMode.Deploy, [new WorkItem(new Target(WS, TargetItem), nb), new WorkItem(new Target(WS, TargetItem), nb)], [1], false)).Message, StringComparison.Ordinal);
        Assert.Contains("overwrite", Assert.Throws<ParseException>(() => NotebookCells.ValidateCellsUsage(CommandMode.Deploy, [new WorkItem(new Target(WS), nb)], [1], false)).Message, StringComparison.Ordinal);
        Assert.Contains("--origin", Assert.Throws<ParseException>(() => NotebookCells.ValidateCellsUsage(CommandMode.Deploy, [new WorkItem(new Target(WS, TargetItem), null, new Target(WS, TargetItem))], [1], false)).Message, StringComparison.Ordinal);
        Assert.Equal("--cells is only valid with notebook deploy", Assert.Throws<ParseException>(() => NotebookCells.ValidateCellsUsage(CommandMode.Compare, [], [1], false)).Message);
        Assert.Contains("Fabric Git", Assert.Throws<ParseException>(() => NotebookCells.ValidateCellsUsage(CommandMode.Deploy, [new WorkItem(new Target(WS, TargetItem), "x.Notebook")], [1], false)).Message, StringComparison.Ordinal);
        NotebookCells.ValidateCellsUsage(CommandMode.Deploy, [new WorkItem(null, nb)], [1], dryRun: true);
        NotebookCells.ValidateCellsUsage(CommandMode.Deploy, [new WorkItem(new Target(WS, TargetItem), nb)], [1], dryRun: false);
    }

    // ---- ops ----

    [Fact]
    public void Download_WritesIpynb()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric();
        var dest = tmp.Combine("out.ipynb");
        var result = NotebookOps.DownloadNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), dest));
        Assert.True(result.Ok, result.Message);
        Assert.True(File.Exists(dest));
        Assert.Equal("ipynb", Assert.Single(fake.Calls("/getDefinition")).Query("format"));
    }

    [Fact]
    public void Download_BareStemGetsIpynb()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric();
        var result = NotebookOps.DownloadNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), tmp.Combine("ETL")), "ETL");
        Assert.True(result.Ok, result.Message);
        Assert.True(File.Exists(tmp.Combine("ETL.ipynb")));
        Assert.StartsWith("downloaded ETL (2222222) -> ", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_Create()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric();
        var src = tmp.Write("demo.ipynb", Nb().ToJsonString());
        var result = NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS), src), displayName: "Demo");
        Assert.True(result.Ok, result.Message);
        Assert.Equal(CreatedId, result.ItemId);
        var create = Assert.Single(fake.Calls("/items"));
        Assert.Equal("Demo", create.Json!["displayName"]!.GetValue<string>());
        Assert.Equal("Notebook", create.Json["type"]!.GetValue<string>());
    }

    [Fact]
    public void Delete_Notebook()
    {
        var fake = new FakeFabric();
        var result = NotebookOps.DeleteNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), null));
        Assert.True(result.Ok);
        Assert.Equal(HttpMethod.Delete, fake.Http.Requests[0].Method);
        Assert.Equal("deleted 2222222", result.Message);
    }

    [Fact]
    public void Deploy_Overwrite()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric();
        var src = tmp.Write("demo.ipynb", Nb().ToJsonString());
        var result = NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), src));
        Assert.True(result.Ok, result.Message);
        Assert.Single(fake.Calls("/getDefinition"));
        Assert.Null(Assert.Single(fake.Calls("/updateDefinition")).Query("updateMetadata"));
    }

    [Fact]
    public void Deploy_OverwritePreservesRemoteLakehouse()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric(remoteMetadata: JsonNode.Parse("""{"dependencies":{"lakehouse":{"default_lakehouse":"lh-id"}}}""")!.AsObject());
        var src = tmp.Write("demo.ipynb", Nb().ToJsonString());
        var result = NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), src));
        Assert.True(result.Ok);
        Assert.Contains("preserved remote lakehouse", result.Message, StringComparison.Ordinal);
        Assert.Equal("lh-id", Decode(fake.LastUpdate!["definition"])["metadata"]!["dependencies"]!["lakehouse"]!["default_lakehouse"]!.GetValue<string>());
    }

    [Fact]
    public void Deploy_OverwriteKeepsExplicitLocalLakehouse()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric(remoteMetadata: JsonNode.Parse("""{"dependencies":{"lakehouse":{"default_lakehouse":"remote-lh"}}}""")!.AsObject());
        var src = tmp.Write("demo.ipynb", Nb(metadata: JsonNode.Parse("""{"dependencies":{"lakehouse":{}}}""")!.AsObject()).ToJsonString());
        var result = NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), src));
        Assert.True(result.Ok);
        Assert.DoesNotContain("preserved remote", result.Message, StringComparison.Ordinal);
        Assert.Empty(Decode(fake.LastUpdate!["definition"])["metadata"]!["dependencies"]!["lakehouse"]!.AsObject());
    }

    [Fact]
    public void Deploy_SelectiveCells()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric(remoteCells: new JsonArray(Cell("r1\n"), Cell("r2\n"), Cell("r3\n")));
        var local = Nb(new JsonArray(Cell("l1\n", new JsonArray(new JsonObject { ["output_type"] = "stream", ["text"] = new JsonArray("hi\n") })), Cell("l2\n"), Cell("l3\n")), new JsonObject { ["local"] = true });
        var src = tmp.Write("demo.ipynb", local.ToJsonString());
        var result = NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), src), cellIndices: [1, 3]);
        Assert.True(result.Ok, result.Message);
        Assert.Contains("cells [1, 3]", result.Message, StringComparison.Ordinal);
        var merged = Decode(fake.LastUpdate!["definition"]);
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["remote"] = true }, merged["metadata"]));
        Assert.Equal("l1\n", merged["cells"]![0]!["source"]![0]!.GetValue<string>());
        Assert.Single(merged["cells"]![0]!["outputs"]!.AsArray());
        Assert.Equal("r2\n", merged["cells"]![1]!["source"]![0]!.GetValue<string>());
        Assert.Equal("l3\n", merged["cells"]![2]!["source"]![0]!.GetValue<string>());
    }

    [Fact]
    public void Deploy_SelectiveCellsMissingRemote()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric(remoteCells: new JsonArray(Cell("r1\n")));
        var src = tmp.Write("demo.ipynb", Nb(new JsonArray(Cell("l1\n"), Cell("l2\n"))).ToJsonString());
        var result = NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), src), cellIndices: [1, 2]);
        Assert.False(result.Ok);
        Assert.Contains("missing index", result.Message, StringComparison.Ordinal);
        Assert.Empty(fake.Calls("/updateDefinition"));
    }

    [Fact]
    public void Deploy_FromOriginPreservesTargetLakehouse()
    {
        var originNb = Nb(new JsonArray(Cell("origin\n")), JsonNode.Parse("""{"dependencies":{"lakehouse":{"default_lakehouse":"dev-lh"},"environment":{"environmentId":"dev-env"}}}""")!.AsObject());
        var targetNb = Nb(metadata: JsonNode.Parse("""{"dependencies":{"lakehouse":{"default_lakehouse":"test-lh"},"environment":{"environmentId":"test-env"}}}""")!.AsObject());
        var fake = new FakeFabric(definitionsByItem: new() { [OriginItem] = originNb, [TargetItem] = targetNb });
        var result = NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS2, TargetItem), null, new Target(WS, OriginItem)));
        Assert.True(result.Ok, result.Message);
        Assert.Contains("preserved remote lakehouse, environment", result.Message, StringComparison.Ordinal);
        Assert.Contains("from origin Origin NB (aaaaaaa)", result.Message, StringComparison.Ordinal);
        var uploaded = Decode(fake.LastUpdate!["definition"]);
        Assert.Equal("origin\n", uploaded["cells"]![0]!["source"]![0]!.GetValue<string>());
        Assert.Equal("test-lh", uploaded["metadata"]!["dependencies"]!["lakehouse"]!["default_lakehouse"]!.GetValue<string>());
        Assert.Equal("test-env", uploaded["metadata"]!["dependencies"]!["environment"]!["environmentId"]!.GetValue<string>());
    }

    [Fact]
    public void Deploy_CreateFromOriginUsesDisplayName()
    {
        var fake = new FakeFabric(definitionsByItem: new() { [OriginItem] = Nb() });
        var result = NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS2), null, new Target(WS, OriginItem)));
        Assert.True(result.Ok, result.Message);
        Assert.Contains("Origin NB", result.Message, StringComparison.Ordinal);
        Assert.Equal("Origin NB", Assert.Single(fake.Calls("/items")).Json!["displayName"]!.GetValue<string>());
    }

    [Fact]
    public void DeployBatch_CachesOriginDefinition()
    {
        var fake = new FakeFabric(definitionsByItem: new() { [OriginItem] = Nb() });
        var results = NotebookOps.RunDeployBatch(fake.Client, [new WorkItem(new Target(WS2), null, new Target(WS, OriginItem)), new WorkItem(new Target(WS), null, new Target(WS, OriginItem))]);
        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Single(fake.Calls("/getDefinition"));
    }

    [Fact]
    public void Deploy_CreateAppliesGuidMap()
    {
        const string lhSrc = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string lhDst = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        using var tmp = new TempDir();
        var nb = Nb(new JsonArray(Cell($"lakehouse = \"{lhSrc}\"\n")), new JsonObject
        {
            ["dependencies"] = new JsonObject
            {
                ["lakehouse"] = new JsonObject { ["default_lakehouse"] = lhSrc, ["default_lakehouse_workspace_id"] = WS },
            },
        });
        var src = tmp.Write("demo.ipynb", nb.ToJsonString());
        var fake = new FakeFabric();
        var result = NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS), src), displayName: "Demo", guidMap: new Dictionary<string, string> { [lhSrc] = lhDst });
        Assert.True(result.Ok, result.Message);
        Assert.Contains("remapped 2 GUID(s)", result.Message, StringComparison.Ordinal);
        var created = Decode(Assert.Single(fake.Calls("/items")).Json!["definition"]);
        Assert.Equal(lhDst, created["metadata"]!["dependencies"]!["lakehouse"]!["default_lakehouse"]!.GetValue<string>());
        Assert.Contains(lhDst, created["cells"]![0]!["source"]![0]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains(lhSrc, File.ReadAllText(src), StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_RejectsBadItems()
    {
        var fake = new FakeFabric();
        Assert.Equal("deploy requires a --target", NotebookOps.DeployNotebook(fake.Client, new WorkItem(null, "a.ipynb")).Message);
        Assert.Equal("deploy requires a local path or remote --origin", NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS), null)).Message);
        Assert.StartsWith("deploy source failed: Notebook file not found: ", NotebookOps.DeployNotebook(fake.Client, new WorkItem(new Target(WS), "missing.ipynb")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FloatRepr_MatchesPython()
    {
        Assert.Equal("1.5", PyJson.FloatRepr(1.5));
        Assert.Equal("100000.0", PyJson.FloatRepr(1e5));
        Assert.Equal("1e+16", PyJson.FloatRepr(1e16));
        Assert.Equal("1000000000000000.0", PyJson.FloatRepr(1e15));
        Assert.Equal("0.0001", PyJson.FloatRepr(0.0001));
        Assert.Equal("1e-05", PyJson.FloatRepr(0.00001));
        Assert.Equal("-0.0", PyJson.FloatRepr(-0.0));
        Assert.Equal("0.1", PyJson.FloatRepr(0.1));
        Assert.Equal("1.2345678901234567e+20", PyJson.FloatRepr(1.2345678901234567e20));
        Assert.Equal("Infinity", PyJson.FloatRepr(double.PositiveInfinity));
    }
    [Fact]
    public void Compare_LocalIpynbIdenticalAndChanged()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric(new JsonArray(Cell("print(1)\n")));
        var same = tmp.Write("same.ipynb", Nb(new JsonArray(Cell("print(1)\n"))).ToJsonString());
        var changed = tmp.Write("changed.ipynb", Nb(new JsonArray(Cell("print(2)\n"))).ToJsonString());

        var identical = NotebookCompare.CompareNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), same));
        Assert.True(identical.Ok && identical.Identical);
        Assert.Equal(string.Empty, identical.DiffText);
        Assert.Equal($"remote Origin NB in WS (1111111)  vs  local `{same}`", identical.Header);
        Assert.Equal("same.ipynb", identical.LocalName);

        var different = NotebookCompare.CompareNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), changed));
        Assert.True(different.Ok && !different.Identical);
        Assert.StartsWith($"nbdiff remote:remote.ipynb local:{changed}\n", different.DiffText, StringComparison.Ordinal);
        Assert.Contains("modified /cells/0/source:", different.DiffText, StringComparison.Ordinal);
        Assert.Equal($"{WS}:{TargetItem}", different.TargetRef);
    }

    [Fact]
    public void Compare_IgnoreOutputsHidesOutputChanges()
    {
        using var tmp = new TempDir();
        var fake = new FakeFabric(new JsonArray(Cell("x = 1\n", new JsonArray(new JsonObject { ["output_type"] = "stream", ["name"] = "stdout", ["text"] = "1\n" }))));
        var local = tmp.Write("nb.ipynb", Nb(new JsonArray(Cell("x = 1\n", new JsonArray(new JsonObject { ["output_type"] = "stream", ["name"] = "stdout", ["text"] = "2\n" })))).ToJsonString());
        var item = new WorkItem(new Target(WS, TargetItem), local);
        Assert.False(NotebookCompare.CompareNotebook(fake.Client, item).Identical);
        Assert.True(NotebookCompare.CompareNotebook(fake.Client, item, ignoreOutputs: true).Identical);
    }

    [Fact]
    public void Compare_OriginToTargetUsesTargetAsLeft()
    {
        var fake = new FakeFabric(definitionsByItem: new()
        {
            [OriginItem] = Nb(new JsonArray(Cell("a = 2\n"))),
            [TargetItem] = Nb(new JsonArray(Cell("a = 1\n"))),
        });
        var result = NotebookCompare.CompareNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), null, new Target(WS2, OriginItem)));
        Assert.True(result.Ok && !result.Identical);
        Assert.StartsWith($"nbdiff target:{WS}:{TargetItem} origin:{WS2}:{OriginItem}\n", result.DiffText, StringComparison.Ordinal);
        Assert.Contains("\u001b[31m-  a = 1", result.DiffText, StringComparison.Ordinal);
        Assert.Contains("\u001b[32m+  a = 2", result.DiffText, StringComparison.Ordinal);
        Assert.StartsWith("origin Origin NB in WS (4444444)  vs  target Origin NB in WS (1111111)", result.Header, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_ValidatesWorkItem()
    {
        var fake = new FakeFabric();
        Assert.Equal("compare requires workspace:artifact target", NotebookCompare.CompareNotebook(fake.Client, new WorkItem(new Target(WS), "x.ipynb")).Error);
        Assert.Equal("compare requires a local path or remote --origin", NotebookCompare.CompareNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), null)).Error);
        Assert.Equal(
            "compare cannot mix a local path and a remote --origin",
            NotebookCompare.CompareNotebook(fake.Client, new WorkItem(new Target(WS, TargetItem), "x.ipynb", new Target(WS, OriginItem))).Error);
        Assert.Empty(fake.Http.Requests);
    }

    [Fact]
    public void Compare_FabricGitTextDiff()
    {
        using var tmp = new TempDir();
        tmp.Write("remote.Notebook/notebook-content.py", "x=1\r\n");
        tmp.Write("local.Notebook/notebook-content.py", "\uFEFFx=2\n");
        tmp.Write("remote.Notebook/.platform", "{}");
        var result = NotebookCompare.DiffFabricGit("hdr", tmp.Combine("remote.Notebook"), tmp.Combine("local.Notebook"), "-", "-", "-");
        Assert.True(result.Ok && !result.Identical);
        Assert.Equal(
            "--- remote/notebook-content.py\n+++ local/notebook-content.py\n@@ -1 +1 @@\n-x=1\n+x=2\n\n--- remote/.platform\n+++ local/.platform (missing)\n",
            result.DiffText);
    }
}
