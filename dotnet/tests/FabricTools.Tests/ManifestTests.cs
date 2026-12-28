using System.Text.Json.Nodes;
using FabricTools.Manifests;
using FabricTools.Parsing;

namespace FabricTools.Tests;

/// <summary>Ports of the core-module cases in <c>tests/test_manifest.py</c>.</summary>
public class ManifestTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Item = "22222222-2222-2222-2222-222222222222";
    private const string Item2 = "33333333-3333-3333-3333-333333333333";

    private sealed record Result(bool Ok, string? ItemId, string? SemanticModelId = null) : IItemResult;

    private static JsonObject ReadJson(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    [Fact]
    public void ResolvePath_AppendsSuffix()
    {
        Assert.Equal("test.ftdep", Manifest.ResolvePath("test"));
        Assert.Equal("test.ftdep", Manifest.ResolvePath("test.FTDEP".ToLowerInvariant()));
        Assert.Equal("test.FTDEP", Manifest.ResolvePath("test.FTDEP"));
        Assert.Equal("demo.ftdep", Path.GetFileName(Manifest.ResolvePath(Path.Combine("dir", "demo"))));
        Assert.Equal("etl.ftdep", Manifest.ResolvePath(@".\etl"));
        Assert.Throws<ManifestException>(() => Manifest.ResolvePath("  "));
    }

    [Fact]
    public void SaveLoad_RoundTripRelativePaths()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("etl.ipynb", "{}");
        var built = Manifest.FromWorkItems([new WorkItem(new Target(WS, Item), nb)], displayNames: ["ETL"]);
        var (path, written) = Manifest.Save(tmp.Combine("deploy"), built);
        Assert.True(written);

        var raw = ReadJson(path);
        Assert.Equal(3, raw["schemaVersion"]!.GetValue<int>());
        Assert.Equal("pack", raw["kind"]!.GetValue<string>());
        var entry = raw["entries"]![0]!;
        Assert.Equal("notebook", entry["kind"]!.GetValue<string>());
        Assert.Equal("etl.ipynb", entry["file"]!.GetValue<string>());
        Assert.Equal("ETL", entry["displayName"]!.GetValue<string>());

        var (items, names) = Manifest.WorkItemsFrom(Manifest.Load(path));
        Assert.Equal(["ETL"], names);
        Assert.Equal(Item, items[0].Target!.ItemId);
        Assert.Equal(nb, items[0].File);
    }

    [Fact]
    public void Save_OutsideManifestDir_UsesParentRelativePaths()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("src/etl.ipynb", "{}");
        var remap = tmp.Write("maps/prod.json", "{}");
        Directory.CreateDirectory(tmp.Combine("packs"));

        var built = Manifest.FromWorkItems([new WorkItem(new Target(WS, Item), nb)], remap: remap);
        var (path, _) = Manifest.Save(tmp.Combine("packs", "deploy"), built);

        var raw = ReadJson(path);
        Assert.Equal("../src/etl.ipynb", raw["entries"]![0]!["file"]!.GetValue<string>());
        Assert.Equal("../maps/prod.json", raw["remap"]!.GetValue<string>());

        var loaded = Manifest.Load(path);
        Assert.Equal(nb, loaded.Entries[0].File);
        Assert.Equal(remap, loaded.Remap);
    }

    [Fact]
    public void Load_AbsolutePathsStillSupported_AndRewrittenRelative()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("etl.ipynb", "{}");
        var payload = new JsonObject
        {
            ["schemaVersion"] = 3,
            ["kind"] = "pack",
            ["entries"] = new JsonArray(new JsonObject { ["kind"] = "notebook", ["workspaceId"] = WS, ["itemId"] = Item, ["file"] = nb }),
        };
        var path = tmp.Write("packs/abs.ftdep", payload.ToJsonString());

        var loaded = Manifest.Load(path);
        Assert.Equal(nb, loaded.Entries[0].File);

        Manifest.Save(path, loaded);
        Assert.Equal("../etl.ipynb", ReadJson(path)["entries"]![0]!["file"]!.GetValue<string>());
    }

    [Fact]
    public void Save_SkipsIdenticalContent_AndWritesCrlfOnWindows()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("etl.ipynb", "{}");
        var built = Manifest.FromWorkItems([new WorkItem(new Target(WS, Item), nb)]);
        var (path, first) = Manifest.Save(tmp.Combine("demo"), built);
        var (_, second) = Manifest.Save(tmp.Combine("demo"), built);
        Assert.True(first);
        Assert.False(second);
        Assert.Equal(OperatingSystem.IsWindows(), File.ReadAllText(path).Contains("\r\n", StringComparison.Ordinal));

        // An LF copy (e.g. written elsewhere) is still "unchanged".
        File.WriteAllText(path, File.ReadAllText(path).ReplaceLineEndings("\n"));
        Assert.False(Manifest.Save(path, built).Written);
    }

    [Fact]
    public void FromWorkItems_CreateGuidBackfillAndValidation()
    {
        var built = Manifest.FromWorkItems([new WorkItem(new Target(WS), "a.ipynb")], itemIdOverrides: [Item2], displayNames: ["A"]);
        Assert.Equal(Item2, built.Entries[0].ItemId);

        Assert.Throws<ManifestException>(() => Manifest.FromWorkItems([]));
        Assert.Throws<ManifestException>(() => Manifest.FromWorkItems([new WorkItem(new Target(WS), "a")], kind: "lakehouse"));
        Assert.Throws<ManifestException>(() => Manifest.FromWorkItems([new WorkItem(null, "a")]));
        Assert.Throws<ManifestException>(() => Manifest.FromWorkItems([new WorkItem(new Target(WS), null)]));
        Assert.Throws<ManifestException>(() => Manifest.FromWorkItems([new WorkItem(new Target(WS), "a", new Target(WS, Item))]));
        Assert.Throws<ManifestException>(() => Manifest.FromWorkItems([new WorkItem(new Target(WS), null, new Target(WS))]));

        var two = Manifest.FromWorkItems([new WorkItem(new Target(WS, Item), "a"), new WorkItem(new Target(WS, Item2), "b")], displayNames: ["Same"]);
        Assert.All(two.Entries, e => Assert.Equal("Same", e.DisplayName));
    }

    [Fact]
    public void WrongKind_Rejected()
    {
        using var tmp = new TempDir();
        var path = tmp.Write("x.ftdep", $$"""{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "semantic-model", "workspaceId": "{{WS}}", "itemId": "{{Item}}", "file": "model.bim"}]}""");
        var exc = Assert.Throws<ManifestException>(() => Manifest.WorkItemsFrom(Manifest.Load(path)));
        Assert.Contains("expected all 'notebook'", exc.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ManifestKinds.Report, "Sales.Report")]
    [InlineData(ManifestKinds.SemanticModel, "Sales.SemanticModel")]
    [InlineData(ManifestKinds.DataflowGen1, "model.json")]
    [InlineData(ManifestKinds.PaginatedReport, "Sales.rdl")]
    [InlineData(ManifestKinds.Dataflow, "Sales.Dataflow")]
    [InlineData(ManifestKinds.OrgApp, "Sales.OrgApp")]
    [InlineData(ManifestKinds.VariableLibrary, "Config.VariableLibrary")]
    [InlineData(ManifestKinds.Environment, "Dev.Environment")]
    [InlineData(ManifestKinds.Udf, "Demo.UserDataFunction")]
    [InlineData(ManifestKinds.Pipeline, "ETL.DataPipeline")]
    public void Kind_RoundTrip(string kind, string file)
    {
        using var tmp = new TempDir();
        var local = tmp.Combine(file);
        var built = Manifest.FromWorkItems([new WorkItem(new Target(WS, Item), local)], kind: kind, displayNames: ["Sales"]);
        var (path, _) = Manifest.Save(tmp.Combine("m"), built);
        var loaded = Manifest.Load(path);
        Assert.Equal(ManifestKinds.Pack, loaded.Kind);
        Assert.Equal(kind, loaded.Entries[0].Kind);
        var (items, names) = Manifest.WorkItemsFrom(loaded, kind);
        Assert.Equal(["Sales"], names);
        Assert.Equal(local, items[0].File);
    }

    [Fact]
    public void ReportSemanticModelId_RoundTrip()
    {
        using var tmp = new TempDir();
        var built = new DeploymentManifest(ManifestKinds.Pack, [new ManifestEntry(ManifestKinds.Report, WS, tmp.Combine("Sales.Report"), Item, "Sales", SemanticModelId: Item2)]);
        var (path, _) = Manifest.Save(tmp.Combine("rpt_sm"), built);
        Assert.Equal(Item2, ReadJson(path)["entries"]![0]!["semanticModelId"]!.GetValue<string>());
        var loaded = Manifest.Load(path);
        Assert.Equal(Item2, loaded.Entries[0].SemanticModelId);
        Assert.Equal([Item2], Manifest.SemanticModelIds(loaded));
        Assert.Contains($"semanticModelId={Item2}", Manifest.FormatInspect(loaded, path), StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteTargets_FromManifest()
    {
        using var tmp = new TempDir();
        var model = tmp.Write("model.json", "{}");
        var built = Manifest.FromWorkItems([new WorkItem(new Target(WS, Item), model), new WorkItem(new Target(WS, Item2), model)], kind: ManifestKinds.DataflowGen1);
        var (path, _) = Manifest.Save(tmp.Combine("df-del"), built);
        var items = Manifest.DeleteTargetsFrom(Manifest.Load(path), ManifestKinds.DataflowGen1);
        Assert.Equal(2, items.Count);
        Assert.Null(items[0].File);
        Assert.Equal(Item, items[0].Target!.ItemId);
    }

    [Fact]
    public void DeleteTargets_RequireItemId()
    {
        using var tmp = new TempDir();
        var model = tmp.Write("model.json", "{}");
        var (path, _) = Manifest.Save(tmp.Combine("create-only"), Manifest.FromWorkItems([new WorkItem(new Target(WS), model)]));
        var exc = Assert.Throws<ManifestException>(() => Manifest.DeleteTargetsFrom(Manifest.Load(path), ManifestKinds.Notebook));
        Assert.Equal($"delete via --manifest requires itemId on every entry; missing on: entries[0] workspaceId={WS}", exc.Message);
    }

    [Fact]
    public void FormatInspect_AndLine()
    {
        var manifest = Manifest.FromWorkItems([new WorkItem(new Target(WS, Item), "a.ipynb")], displayNames: ["it's"]);
        var text = Manifest.FormatInspect(manifest, "m.ftdep");
        Assert.Contains("kind: pack", text, StringComparison.Ordinal);
        Assert.Contains($"  1. [notebook] {WS}:{Item} <- a.ipynb, name=\"it's\"", text, StringComparison.Ordinal);
        Assert.StartsWith("manifest: m.ftdep\nschemaVersion: 3\n", text, StringComparison.Ordinal);
        Assert.Equal("demo.ftdep  kind=pack[notebook]  schemaVersion=3  entries=1", Manifest.FormatInspectLine(manifest, "demo.ftdep"));

        var create = Manifest.FromWorkItems([new WorkItem(new Target(WS), "a.ipynb")]);
        Assert.Contains($"{WS} (create) <- a.ipynb", Manifest.FormatInspect(create), StringComparison.Ordinal);
    }

    [Fact]
    public void ListPaths_SortedFtdepOnly()
    {
        using var tmp = new TempDir();
        tmp.Write("b.ftdep", "{}");
        tmp.Write("A.FTDEP", "{}");
        tmp.Write(".ftdep", "{}");
        tmp.Write("notes.txt", "x");
        Assert.Equal(["A.FTDEP", "b.ftdep"], Manifest.ListPaths(tmp.Path).Select(Path.GetFileName));
        Assert.Throws<ManifestException>(() => Manifest.ListPaths(tmp.Combine("missing")));
    }

    [Fact]
    public void ResultOverrides()
    {
        IItemResult[] results = [new Result(true, Item2, Item), new Result(false, Item), new Result(true, null)];
        Assert.Equal([Item2, null, null], Manifest.ItemIdOverridesFromResults(results));
        Assert.Equal([Item, null, null], Manifest.SemanticModelIdOverridesFromResults(results));
    }

    [Fact]
    public void ResolveInspectTarget_DirectoryOrStem()
    {
        using var tmp = new TempDir();
        Directory.CreateDirectory(tmp.Combine("jobs"));
        Assert.Equal(tmp.Combine("jobs"), Manifest.ResolveInspectTarget(tmp.Combine("jobs")));
        Assert.Equal("demo.ftdep", Path.GetFileName(Manifest.ResolveInspectTarget(tmp.Combine("demo"))));
    }

    [Fact]
    public void DeleteAndMoveFile()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("etl.ipynb", "{}");
        var built = Manifest.FromWorkItems([new WorkItem(new Target(WS, Item), nb)]);

        var (demo, _) = Manifest.Save(tmp.Combine("demo"), built);
        Assert.Equal(demo, Manifest.DeleteFile(demo));
        Assert.False(File.Exists(demo));
        Assert.Contains("manifest not found", Assert.Throws<ManifestException>(() => Manifest.DeleteFile(demo)).Message, StringComparison.Ordinal);

        var (source, _) = Manifest.Save(tmp.Combine("demo"), built);
        var dest = tmp.Combine("subdir", "renamed.ftdep");
        Manifest.MoveFile(source, dest);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(dest));

        Assert.Equal("source and destination are the same path", Assert.Throws<ManifestException>(() => Manifest.MoveFile(dest, dest.ToUpperInvariant())).Message);
        Directory.CreateDirectory(tmp.Combine("dir.ftdep"));
        Assert.Contains("destination is a directory", Assert.Throws<ManifestException>(() => Manifest.MoveFile(dest, tmp.Combine("dir"))).Message, StringComparison.Ordinal);

        // Overwrite an existing destination.
        var (again, _) = Manifest.Save(tmp.Combine("again"), built);
        Manifest.MoveFile(again, dest);
        Assert.True(File.Exists(dest));
    }

    [Fact]
    public void OriginManifest_RoundTrip()
    {
        using var tmp = new TempDir();
        var built = Manifest.FromWorkItems([new WorkItem(new Target(WS, Item2), null, new Target(WS, Item))]);
        var (path, _) = Manifest.Save(tmp.Combine("origin-deploy"), built);
        var entry = ReadJson(path)["entries"]![0]!.AsObject();
        Assert.Equal(WS, entry["originWorkspaceId"]!.GetValue<string>());
        Assert.Equal(Item, entry["originItemId"]!.GetValue<string>());
        Assert.False(entry.ContainsKey("file"));

        var loaded = Manifest.Load(path);
        var (items, _) = Manifest.WorkItemsFrom(loaded);
        Assert.Null(items[0].File);
        Assert.Equal(Item, items[0].Origin!.ItemId);
        Assert.Contains($"<- {WS}:{Item}", Manifest.FormatInspect(loaded), StringComparison.Ordinal);
    }

    [Fact]
    public void PackRemapPaths_RoundTripAndLoad()
    {
        using var tmp = new TempDir();
        const string src = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string dst = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        const string other = "cccccccc-cccc-cccc-cccc-cccccccccccc";
        var nb = tmp.Write("etl.ipynb", "{}");
        var packMap = tmp.Write("pack.remap.json", $"{{\"{src}\": \"{dst}\"}}");
        var entryMap = tmp.Write("entry.remap.json", $"{{\"{src}\": \"{other}\"}}");
        var built = new DeploymentManifest(
            ManifestKinds.Pack,
            [
                new ManifestEntry(ManifestKinds.Notebook, WS, nb, Item, Remap: entryMap),
                new ManifestEntry(ManifestKinds.Pipeline, WS, nb, Item2),
                new ManifestEntry(ManifestKinds.Report, WS, nb, Item2),
            ],
            Remap: packMap);

        var (path, _) = Manifest.Save(tmp.Combine("pack"), built);
        var raw = ReadJson(path);
        Assert.Equal("pack.remap.json", raw["remap"]!.GetValue<string>());
        Assert.Equal("entry.remap.json", raw["entries"]![0]!["remap"]!.GetValue<string>());
        Assert.False(raw["entries"]![1]!.AsObject().ContainsKey("remap"));

        var loaded = Manifest.Load(path);
        Assert.Equal(entryMap, Manifest.EffectiveRemapPath(loaded, loaded.Entries[0]));
        Assert.Equal(packMap, Manifest.EffectiveRemapPath(loaded, loaded.Entries[1]));
        var specs = Manifest.EntryGuidMaps(loaded);
        Assert.Equal(other, specs[0]!.Mapping[src]);
        Assert.Equal(dst, specs[1]!.Mapping[src]);
        Assert.Null(specs[2]); // report does not honour remap
    }

    [Fact]
    public void Parameters_RoundTripAndInspect()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("etl.ipynb", "{}");
        var notebookParameters = new JsonObject { ["env"] = "prod", ["n"] = 5, ["rate"] = 0.5, ["debug"] = true };
        var pipelineParameters = new JsonObject { ["tables"] = new JsonArray("a", "b"), ["opts"] = new JsonObject { ["k"] = 1 } };
        var built = new DeploymentManifest(
            ManifestKinds.Pack,
            [
                new ManifestEntry(ManifestKinds.Notebook, WS, nb, Item, Parameters: notebookParameters),
                new ManifestEntry(ManifestKinds.Pipeline, WS, nb, Item2, Parameters: pipelineParameters),
                new ManifestEntry(ManifestKinds.Notebook, WS, nb, Item2),
            ]);

        var (path, _) = Manifest.Save(tmp.Combine("pack"), built);
        var raw = ReadJson(path);
        Assert.Equal("""{"env":"prod","n":5,"rate":0.5,"debug":true}""", raw["entries"]![0]!["parameters"]!.ToJsonString());
        Assert.Equal("""{"tables":["a","b"],"opts":{"k":1}}""", raw["entries"]![1]!["parameters"]!.ToJsonString());
        Assert.False(raw["entries"]![2]!.AsObject().ContainsKey("parameters"));

        var loaded = Manifest.Load(path);
        Assert.True(JsonNode.DeepEquals(notebookParameters, loaded.Entries[0].Parameters));
        Assert.True(JsonNode.DeepEquals(pipelineParameters, loaded.Entries[1].Parameters));
        Assert.Null(loaded.Entries[2].Parameters);
        Assert.Contains(", parameters=env,n,rate,debug", Manifest.FormatInspect(loaded), StringComparison.Ordinal);
        Assert.False(Manifest.Save(path, loaded).Written);
    }

    [Theory]
    [InlineData("report", "{\"a\": 1}", "entries[0].parameters is only allowed on notebook and pipeline entries (not report)")]
    [InlineData("notebook", "[1]", "entries[0].parameters must be an object")]
    [InlineData("notebook", "{\"a\": null}", "entries[0].parameters.a must be a string, number or boolean in")]
    [InlineData("notebook", "{\"a\": [1]}", "entries[0].parameters.a must be a string, number or boolean in")]
    [InlineData("pipeline", "{\"a\": null}", "entries[0].parameters.a must be a string, number or boolean (or an array / object)")]
    public void Parameters_Rejected(string kind, string parameters, string message)
    {
        using var tmp = new TempDir();
        var path = tmp.Write(
            "x.ftdep",
            $$"""{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "{{kind}}", "workspaceId": "{{WS}}", "itemId": "{{Item}}", "file": "x", "parameters": {{parameters}}}]}""");
        Assert.Contains(message, Assert.Throws<ManifestException>(() => Manifest.Load(path)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parameters_KeptWhenSyncRewritesTheManifest()
    {
        using var tmp = new TempDir();
        using var console = new ConsoleScope();
        var nb = tmp.Write("etl.ipynb", "{}");
        var parameters = new JsonObject { ["env"] = "prod" };
        var (path, _) = Manifest.Save(
            tmp.Combine("etl"),
            new DeploymentManifest(ManifestKinds.Pack, [new ManifestEntry(ManifestKinds.Notebook, WS, nb, Parameters: parameters)]));

        // A create backfills itemId, so the file is written again.
        FabricTools.Sync.SyncCommon.WriteManifestAfterSuccess(
            path, [new WorkItem(new Target(WS, null), nb)], null, [new FabricTools.Sync.OpResult(true, "ok", WS, Item)]);
        var loaded = Manifest.Load(path);
        Assert.Equal(Item, loaded.Entries[0].ItemId);
        Assert.True(JsonNode.DeepEquals(parameters, loaded.Entries[0].Parameters));
    }

    [Fact]
    public void PackMissingRemapFile_Fails()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("etl.ipynb", "{}");
        var built = new DeploymentManifest(ManifestKinds.Pack, [new ManifestEntry(ManifestKinds.Notebook, WS, nb, Item)], Remap: tmp.Combine("missing.remap.json"));
        var (path, _) = Manifest.Save(tmp.Combine("pack"), built);
        var exc = Assert.Throws<ManifestException>(() => Manifest.EntryGuidMaps(Manifest.Load(path)));
        Assert.Equal($"entries[0] remap failed ({tmp.Combine("missing.remap.json")}): GUID map file not found: {tmp.Combine("missing.remap.json")}", exc.Message);
    }

    [Fact]
    public void GroupPackEntries_OrdersModelBeforeReport()
    {
        ManifestEntry E(string kind) => new(kind, WS, "x", Item);
        ManifestEntry[] entries =
        [
            E(ManifestKinds.Notebook), E(ManifestKinds.Report), E(ManifestKinds.SemanticModel),
            E(ManifestKinds.Environment), E(ManifestKinds.OrgApp), E(ManifestKinds.VariableLibrary), E(ManifestKinds.Notebook),
        ];
        Assert.Equal(
            [ManifestKinds.SemanticModel, ManifestKinds.Report, ManifestKinds.VariableLibrary, ManifestKinds.Environment, ManifestKinds.Notebook, ManifestKinds.OrgApp],
            Manifest.GroupPackEntriesByKind(entries).Select(g => g.Kind));
        Assert.Equal(2, Manifest.GroupPackEntriesByKind(entries).Single(g => g.Kind == ManifestKinds.Notebook).Entries.Count);
        Assert.Equal(
            [ManifestKinds.OrgApp, ManifestKinds.Notebook, ManifestKinds.Environment, ManifestKinds.VariableLibrary, ManifestKinds.Report, ManifestKinds.SemanticModel],
            Manifest.GroupPackEntriesByKind(entries, reverse: true).Select(g => g.Kind));
    }

    [Fact]
    public void MixedPack_RejectedByKindCommand()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("etl.ipynb", "{}");
        var built = new DeploymentManifest(ManifestKinds.Pack, [new ManifestEntry(ManifestKinds.Notebook, WS, nb, Item), new ManifestEntry(ManifestKinds.Dataflow, WS, nb, Item2)]);
        var (path, _) = Manifest.Save(tmp.Combine("mixed"), built);
        var exc = Assert.Throws<ManifestException>(() => Manifest.WorkItemsFrom(Manifest.Load(path), ManifestKinds.Notebook));
        Assert.Equal(
            "manifest pack entry kinds are [dataflow, notebook], expected all 'notebook' for this command (use fabric-tools pack for mixed packs)",
            exc.Message);
    }

    [Fact]
    public void Save_RejectsInvalidManifests()
    {
        using var tmp = new TempDir();
        var entry = new ManifestEntry(ManifestKinds.Notebook, WS, "a", Item);
        Assert.Throws<ManifestException>(() => Manifest.Save(tmp.Combine("x"), new DeploymentManifest(ManifestKinds.Pack, [])));
        Assert.Throws<ManifestException>(() => Manifest.Save(tmp.Combine("x"), new DeploymentManifest("notebook", [entry])));
        Assert.Throws<ManifestException>(() => Manifest.Save(tmp.Combine("x"), new DeploymentManifest(ManifestKinds.Pack, [entry], SchemaVersion: 2)));
    }
}
