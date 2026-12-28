using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Cli;
using FabricTools.Cli.Commands;
using FabricTools.Clients;
using FabricTools.Kinds.Notebook;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;

namespace FabricTools.Tests;

/// <summary>Orchestrator, dry-run checks, compare table and the <c>notebook</c> CLI (ports test_validate / test_compare_print / CLI cases).</summary>
[Collection(SerialConsoleTests.Name)]
public class SyncTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string WS2 = "22222222-2222-2222-2222-222222222222";
    private const string Item = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Item2 = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string Created = "99999999-9999-9999-9999-999999999999";
    private const string EmptyNotebook = """{"nbformat":4,"nbformat_minor":5,"metadata":{},"cells":[]}""";

    private static readonly Func<string, string?> NoEnv = _ => null;

    /// <summary>Minimal Fabric: workspaces "Dev", notebooks "NB", list → two notebooks, getDefinition → <see cref="Remote"/>.</summary>
    private sealed class Fake
    {
        public Fake(string itemType = "Notebook")
        {
            ItemType = itemType;
            Http = new MockHttp(Handle);
        }

        public string ItemType { get; }

        public MockHttp Http { get; }

        public JsonObject Remote { get; set; } = JsonNode.Parse(EmptyNotebook)!.AsObject();

        public bool MissingItems { get; set; }

        public bool FailUpdate { get; set; }

        public FabricClient Client() => Http.Fabric();

        public List<SeenRequest> Calls(HttpMethod method, string suffix) =>
            [.. Http.Requests.Where(r => r.Method == method && r.Path.EndsWith(suffix, StringComparison.Ordinal))];

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (request.Method == HttpMethod.Get && path.EndsWith("/items", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject
                {
                    ["value"] = new JsonArray(
                        new JsonObject { ["id"] = Item, ["displayName"] = "Demo ETL", ["type"] = "Notebook" },
                        new JsonObject { ["id"] = Item2, ["displayName"] = "Other", ["type"] = "Notebook" }),
                });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/items/", StringComparison.Ordinal))
            {
                return MissingItems
                    ? MockHttp.Respond(404, new JsonObject { ["errorCode"] = "ItemNotFound", ["message"] = "missing" })
                    : MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["displayName"] = "NB", ["type"] = ItemType });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "Dev" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(Remote.ToJsonString()));
                return MockHttp.Respond(200, new JsonObject
                {
                    ["definition"] = new JsonObject
                    {
                        ["format"] = "ipynb",
                        ["parts"] = new JsonArray(new JsonObject
                        {
                            ["path"] = NotebookDefinition.IpynbPartPath,
                            ["payload"] = payload,
                            ["payloadType"] = "InlineBase64",
                        }),
                    },
                });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/items", StringComparison.Ordinal))
            {
                return MockHttp.Respond(201, new JsonObject { ["id"] = Created, ["displayName"] = "demo", ["type"] = "Notebook" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                return FailUpdate
                    ? MockHttp.Respond(500, new JsonObject { ["errorCode"] = "Boom", ["message"] = "server exploded" })
                    : MockHttp.Respond(200);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static string Notebook(TempDir tmp, string name = "demo.ipynb", string source = "x = 1\n")
    {
        var nb = new JsonObject
        {
            ["nbformat"] = 4,
            ["nbformat_minor"] = 5,
            ["metadata"] = new JsonObject(),
            ["cells"] = new JsonArray(new JsonObject
            {
                ["cell_type"] = "code",
                ["execution_count"] = null,
                ["metadata"] = new JsonObject(),
                ["outputs"] = new JsonArray(),
                ["source"] = source,
            }),
        };
        return tmp.Write(name, nb.ToJsonString());
    }

    private static (int Code, string Out, string Err) Run(
        Fake fake,
        SyncRequest request,
        string? input = null,
        IReadOnlyList<string>? cells = null)
    {
        using var scope = new ConsoleScope(input);
        var code = NotebookSync.RunNotebookCommand(request, cells, makeClient: fake.Client);
        return (code, Plain(scope.Out.Output), Plain(scope.Err.Output));
    }

    private static string Plain(string text) => Ui.Echo.StripAnsi(text).Replace("\r", string.Empty, StringComparison.Ordinal);

    private static SyncRequest Request(
        CommandMode mode,
        string[]? targets = null,
        string[]? origins = null,
        bool silent = true,
        bool dryRun = false,
        string? filter = null,
        string[]? remap = null,
        string? manifest = null,
        Func<string, string?>? getEnv = null) => new()
        {
            Mode = mode,
            TargetValues = targets,
            OriginValues = origins,
            Silent = silent,
            DryRun = dryRun,
            NameFilter = filter,
            RemapValues = remap,
            Manifest = manifest,
            GetEnv = getEnv ?? NoEnv,
        };

    // --- validate.run_dry_run (tests/test_validate.py) ---

    [Fact]
    public void DryRun_LocalOk()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("demo.ipynb", EmptyNotebook);
        var results = NotebookValidate.RunDryRun(CommandMode.Deploy, [new WorkItem(null, nb)], null, hasTargets: false, hasFiles: true);
        var only = Assert.Single(results);
        Assert.True(only.Ok);
        Assert.EndsWith("(ipynb)", only.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DryRun_BroadcastFileValidatedOnce()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("demo.ipynb", EmptyNotebook);
        var fake = new Fake();
        var results = NotebookValidate.RunDryRun(
            CommandMode.Deploy,
            [new WorkItem(new Target(WS, Item), nb), new WorkItem(new Target(WS2, Item2), nb)],
            fake.Client(),
            hasTargets: true,
            hasFiles: true);
        Assert.Single(results, r => r.Ok && r.Message.StartsWith("local ok:", StringComparison.Ordinal));
        Assert.Equal(4, results.Count(r => r.Ok && r.Message.StartsWith("remote ok:", StringComparison.Ordinal)));
    }

    [Fact]
    public void DryRun_RemoteWrongType()
    {
        var results = NotebookValidate.RunDryRun(
            CommandMode.Download, [new WorkItem(new Target(WS, Item), null)], new Fake("Lakehouse").Client(), hasTargets: true, hasFiles: false);
        Assert.Contains(results, r => !r.Ok && r.Message == "remote fail: target 'NB' (aaaaaaa) is type Lakehouse, expected Notebook");
    }

    [Fact]
    public void DryRun_RemoteMissingItem()
    {
        var fake = new Fake { MissingItems = true };
        var results = NotebookValidate.RunDryRun(
            CommandMode.Compare, [new WorkItem(new Target(WS, Item), null)], fake.Client(), hasTargets: true, hasFiles: false);
        Assert.Contains(results, r => !r.Ok && r.Message.StartsWith("remote fail: target aaaaaaa — ", StringComparison.Ordinal));
    }

    [Fact]
    public void DryRun_OriginOk()
    {
        var results = NotebookValidate.RunDryRun(
            CommandMode.Deploy,
            [new WorkItem(new Target(WS, Item2), null, new Target(WS, Item))],
            new Fake().Client(),
            hasTargets: true,
            hasFiles: false,
            hasOrigins: true);
        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Equal(
            [
                "remote ok: workspace 'Dev' (1111111)",
                "remote ok: origin notebook 'NB' (aaaaaaa) [deploy]",
                "remote ok: target notebook 'NB' (bbbbbbb) [deploy]",
            ],
            results.Select(r => r.Message));
    }

    [Fact]
    public void DryRun_DeleteNotebook()
    {
        var results = NotebookValidate.RunDryRun(
            CommandMode.Delete, [new WorkItem(new Target(WS, Item), null)], new Fake().Client(), hasTargets: true, hasFiles: false);
        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Contains(results, r => r.Message.EndsWith("[delete]", StringComparison.Ordinal));
    }

    [Fact]
    public void DryRun_CellsCheckedLocallyAndRemotely()
    {
        using var tmp = new TempDir();
        var nb = Notebook(tmp);
        var fake = new Fake();
        var results = NotebookValidate.RunDryRun(
            CommandMode.Deploy, [new WorkItem(new Target(WS, Item), nb)], fake.Client(), hasTargets: true, hasFiles: true, cellIndices: [1]);
        Assert.Contains(results, r => r.Ok && r.Message == "cells ok (local): [1] in " + Display.DisplayFormat.FormatLocalPath(nb));
        Assert.Contains(results, r => !r.Ok && r.Message.StartsWith("cells fail: remote aaaaaaa — ", StringComparison.Ordinal));
    }

    // --- compare_print (tests/test_compare_print.py) ---

    [Fact]
    public void CompareStatus_Tokens()
    {
        Assert.Equal("identical", CompareTable.Status(new CompareResult(true, true, "h", RemoteName: "A")));
        Assert.Equal("differences", CompareTable.Status(new CompareResult(true, false, "h", RemoteName: "A")));
        Assert.Equal("error", CompareTable.Status(new CompareResult(false, false, "h", Error: "boom", RemoteName: "A")));
        Assert.Equal("error", CompareTable.Status(new CompareResult(false, false, "h")));
    }

    [Fact]
    public void CompareTable_Alignment()
    {
        var text = CompareTable.Format(
        [
            new CompareResult(true, true, "h", RemoteName: "Projects", LocalName: "Projects.Report", TargetRef: "ws:item"),
            new CompareResult(true, false, "h", "---\n+++", RemoteName: "Sales", LocalName: "Sales.Report", TargetRef: "ws:other"),
        ]);
        Assert.Equal(
            "REMOTE    LOCAL            STATUS       TARGET  \n" +
            "Projects  Projects.Report  identical    ws:item \n" +
            "Sales     Sales.Report     differences  ws:other",
            text);
    }

    [Fact]
    public void CompareRowCells_Defaults() =>
        Assert.Equal(["-", "-", "identical", "-"], CompareTable.RowCells(new CompareResult(true, true, "h")));

    [Fact]
    public void CompareTable_BlankLineBeforeDiff()
    {
        using var scope = new ConsoleScope();
        CompareTable.Print([new CompareResult(true, false, "h", "--- remote\n+++ local\n", RemoteName: "A", LocalName: "B", TargetRef: "ws:item")]);
        var lines = scope.Out.Output.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        Assert.Contains("differences", lines[1], StringComparison.Ordinal);
        Assert.Equal(string.Empty, lines[2]);
        Assert.Equal("--- remote", lines[3]);
        Assert.Equal("+++ local", lines[4]);
    }

    // --- sync/common.py (tests/test_manifest.py) ---

    [Fact]
    public void ResolveInputs_FromManifest()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("etl.ipynb", "{}");
        Manifest.Save(tmp.Combine("test"), Manifest.FromWorkItems([new WorkItem(new Target(WS, Item), nb)], displayNames: ["ETL"]));
        var bundle = SyncCommon.ResolveSyncInputs(
            CommandMode.Compare, ManifestKinds.Notebook, null, null, dryRun: false, names: null, manifest: tmp.Combine("test"));
        Assert.True(bundle.HasTargets && bundle.HasFiles && !bundle.HasOrigins);
        Assert.Equal(["ETL"], bundle.ResolvedNames!);
        Assert.Equal(Path.GetFullPath(nb), bundle.Items[0].File);
    }

    [Fact]
    public void WriteManifest_SkipsFailures()
    {
        using var tmp = new TempDir();
        SyncCommon.WriteManifestAfterSuccess(
            tmp.Combine("out"), [new WorkItem(new Target(WS, Item), tmp.Combine("a.ipynb"))], null, [new OpResult(false, "nope", WS, Item)]);
        Assert.False(File.Exists(tmp.Combine("out.ftdep")));
    }

    [Fact]
    public void WriteManifest_BackfillsCreatedItemId()
    {
        using var tmp = new TempDir();
        using var scope = new ConsoleScope();
        var nb = tmp.Write("a.ipynb", "{}");
        SyncCommon.WriteManifestAfterSuccess(
            tmp.Combine("out"), [new WorkItem(new Target(WS), nb)], ["A"], [new OpResult(true, "created", WS, Item2)]);
        var data = JsonNode.Parse(File.ReadAllText(tmp.Combine("out.ftdep")))!;
        Assert.Equal(Item2, data["entries"]![0]!["itemId"]!.GetValue<string>());
        Assert.Contains("Wrote manifest:", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteManifest_SilentWhenUnchanged()
    {
        using var tmp = new TempDir();
        using var scope = new ConsoleScope();
        var nb = tmp.Write("a.ipynb", "{}");
        var items = new List<WorkItem> { new(new Target(WS, Item), nb) };
        Manifest.Save(tmp.Combine("out"), Manifest.FromWorkItems(items, displayNames: ["A"]));
        SyncCommon.WriteManifestAfterSuccess(tmp.Combine("out"), items, ["A"], [new OpResult(true, "ok", WS, Item)]);
        Assert.DoesNotContain("Wrote manifest:", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteManifest_KeepsExistingDisplayNamesWhenRunHasNone()
    {
        using var tmp = new TempDir();
        using var scope = new ConsoleScope();
        var nb = tmp.Write("a.ipynb", "{}");
        var items = new List<WorkItem> { new(new Target(WS, Item), nb) };
        Manifest.Save(tmp.Combine("out"), Manifest.FromWorkItems(items, displayNames: ["A"]));
        SyncCommon.WriteManifestAfterSuccess(tmp.Combine("out"), items, null, compareResults: []);
        Assert.Equal("A", Manifest.Load(tmp.Combine("out.ftdep")).Entries[0].DisplayName);
        Assert.DoesNotContain("Wrote manifest:", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteManifest_KeepsExistingSemanticModelIdWhenRunHasNone()
    {
        using var tmp = new TempDir();
        using var scope = new ConsoleScope();
        var folder = tmp.Combine("Sales.Report");
        var items = new List<WorkItem> { new(new Target(WS, Item), folder) };
        Manifest.Save(tmp.Combine("out"), Manifest.FromWorkItems(items, ManifestKinds.Report, semanticModelIdOverrides: [Item2]));
        SyncCommon.WriteManifestAfterSuccess(tmp.Combine("out"), items, null, compareResults: [], kind: ManifestKinds.Report);
        Assert.Equal(Item2, Manifest.Load(tmp.Combine("out.ftdep")).Entries[0].SemanticModelId);
        Assert.DoesNotContain("Wrote manifest:", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveDeployNames_BroadcastsAndValidatesCount()
    {
        var items = new List<WorkItem> { new(new Target(WS), "a/ETL.ipynb"), new(new Target(WS2), null, new Target(WS, Item)) };
        Assert.Equal(["ETL", string.Empty], SyncCommon.ResolveDeployNames(items, null, NotebookDefinition.DisplayNameFromPath));
        Assert.Equal(["X", "X"], SyncCommon.ResolveDeployNames(items, ["X"], NotebookDefinition.DisplayNameFromPath));
        var exc = Assert.Throws<ParseException>(() => SyncCommon.ResolveDeployNames(items, ["A", "B", "C"], NotebookDefinition.DisplayNameFromPath));
        Assert.Equal("--name count must be 1 or match target count (2); got 3", exc.Message);
    }

    // --- run_sync_command end to end (notebook kind) ---

    [Fact]
    public void Deploy_OverwriteSilent_UpdatesAndExitsOk()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var (code, output, _) = Run(fake, Request(CommandMode.Deploy, [$"{WS}:{Item}"], [Notebook(tmp)]));
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Single(fake.Calls(HttpMethod.Post, "/updateDefinition"));
        Assert.Contains("updated NB (aaaaaaa) from ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("GUID:", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_CreateEchoesFullGuid()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var (code, output, _) = Run(fake, Request(CommandMode.Deploy, [WS], [Notebook(tmp)]));
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("created demo (9999999)", output, StringComparison.Ordinal);
        Assert.Contains($"GUID: {WS}:{Created}\n", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_ApiFailure_ErrorPanelExitsTwo()
    {
        using var tmp = new TempDir();
        var fake = new Fake { FailUpdate = true };
        var (code, _, err) = Run(fake, Request(CommandMode.Deploy, [$"{WS}:{Item}"], [Notebook(tmp)]));
        Assert.Equal(ExitCodes.Api, code);
        Assert.Contains("Error", err, StringComparison.Ordinal);
        Assert.Contains("overwrite failed NB (aaaaaaa)", err, StringComparison.Ordinal);
        Assert.Contains("errorCode=Boom", err, StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_ConfirmListsTargetsAndDeclineAborts()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var nb = Notebook(tmp);
        var (code, output, err) = Run(fake, Request(CommandMode.Deploy, [$"{WS}:{Item}"], [nb], silent: false), input: "n\n");
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("About to overwrite remote notebook(s):", output, StringComparison.Ordinal);
        Assert.Contains($"  - NB (aaaaaaa, type=Notebook) in Dev (1111111) with `{Display.DisplayFormat.FormatLocalPath(nb)}`", output, StringComparison.Ordinal);
        Assert.Contains("Are you sure? [y/N]: ", output, StringComparison.Ordinal);
        Assert.Contains("Aborted by user.", err, StringComparison.Ordinal);
        Assert.Empty(fake.Calls(HttpMethod.Post, "/updateDefinition"));
    }

    [Fact]
    public void Delete_WildcardWithFilter_DeletesOnlyMatches()
    {
        var fake = new Fake();
        var (code, output, _) = Run(fake, Request(CommandMode.Delete, [$"{WS}:*"], filter: "demo"));
        Assert.Equal(ExitCodes.Ok, code);
        var delete = Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Delete);
        Assert.EndsWith($"/notebooks/{Item}", delete.Path, StringComparison.Ordinal);
        Assert.Contains("type=Notebook", fake.Http.Requests.First(r => r.Path.EndsWith("/items", StringComparison.Ordinal)).Uri.Query, StringComparison.Ordinal);
        Assert.Contains("deleted", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Filter_WithoutWildcard_IsUserError()
    {
        var fake = new Fake();
        var (code, _, err) = Run(fake, Request(CommandMode.Delete, [$"{WS}:{Item}"], filter: "demo"));
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("--filter / -f is only valid with workspaceId:*", err, StringComparison.Ordinal);
        Assert.Empty(fake.Http.Requests);
    }

    [Fact]
    public void Remap_OutsideDeploy_IsUserError()
    {
        var fake = new Fake();
        var (code, _, err) = Run(fake, Request(CommandMode.Download, origins: [$"{WS}:{Item}"], remap: ["map.json"]));
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("--remap / -r is only valid with deploy", err, StringComparison.Ordinal);
    }

    [Fact]
    public void Cells_WithCreate_IsUserError()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var (code, _, err) = Run(fake, Request(CommandMode.Deploy, [WS], [Notebook(tmp)]), cells: ["1"]);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("Error", err, StringComparison.Ordinal);
        Assert.Empty(fake.Http.Requests);
    }

    [Fact]
    public void DryRun_DeployWithRemap_PrintsChecksAndRemapNote()
    {
        using var tmp = new TempDir();
        var map = tmp.Write("map.json", $$"""{"{{Item}}": "{{Item2}}"}""");
        var fake = new Fake();
        var (code, output, _) = Run(fake, Request(CommandMode.Deploy, [$"{WS}:{Item}"], [Notebook(tmp)], dryRun: true, remap: [map]));
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("local ok: ", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target notebook 'NB' (aaaaaaa) [deploy]", output, StringComparison.Ordinal);
        Assert.Contains("remap ok: ", output, StringComparison.Ordinal);
        Assert.Empty(fake.Calls(HttpMethod.Post, "/updateDefinition"));
    }

    [Fact]
    public void DryRun_Download_TreatsLocalPathAsDestination()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        SyncRequest Download(string path, string? manifest = null) =>
            Request(CommandMode.Download, [path], [$"{WS}:{Item}"], dryRun: true, manifest: manifest);

        // A bare stem gets its extension, on screen and in the manifest.
        var (created, output, _) = Run(fake, Download(tmp.Combine("new"), tmp.Combine("plan")));
        Assert.Equal(ExitCodes.Ok, created);
        Assert.Contains("new.ipynb (will be created)", output, StringComparison.Ordinal);
        Assert.False(File.Exists(tmp.Combine("new.ipynb")));
        var data = JsonNode.Parse(File.ReadAllText(tmp.Combine("plan.ftdep")))!;
        Assert.Equal("new.ipynb", data["entries"]![0]!["file"]!.GetValue<string>());

        var (loaded, loadedOut, _) = Run(fake, Request(CommandMode.Download, dryRun: true, manifest: tmp.Combine("plan")));
        Assert.Equal(ExitCodes.Ok, loaded);
        Assert.Contains("new.ipynb (will be created)", loadedOut, StringComparison.Ordinal);

        // The old content is replaced, so it need not be a valid notebook.
        var (existing, existingOut, _) = Run(fake, Download(tmp.Write("old.ipynb", "not json")));
        Assert.Equal(ExitCodes.Ok, existing);
        Assert.Contains("old.ipynb (will be overwritten)", existingOut, StringComparison.Ordinal);
        Assert.Equal("not json", File.ReadAllText(tmp.Combine("old.ipynb")));

        Directory.CreateDirectory(tmp.Combine("dir.ipynb"));
        var (wrong, _, err) = Run(fake, Download(tmp.Combine("dir.ipynb")));
        Assert.Equal(ExitCodes.User, wrong);
        Assert.Contains("local fail", err, StringComparison.Ordinal);
    }

    [Fact]
    public void DryRun_DownloadWithoutPath_ShowsDefaultPath()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var (code, output, _) = Run(
            fake, Request(CommandMode.Download, null, [$"{WS}:{Item}"], dryRun: true, manifest: tmp.Combine("plan")));
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("local ok: NB.ipynb (will be created)", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target notebook 'NB'", output, StringComparison.Ordinal);
        Assert.False(File.Exists("NB.ipynb"));
        var data = JsonNode.Parse(File.ReadAllText(tmp.Combine("plan.ftdep")))!;
        Assert.EndsWith("NB.ipynb", data["entries"]![0]!["file"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void DryRun_DownloadWithoutPath_MissingItemShowsNoPath()
    {
        using var tmp = new TempDir();
        var fake = new Fake { MissingItems = true };
        var (code, output, err) = Run(fake, Request(CommandMode.Download, null, [$"{WS}:{Item}"], dryRun: true));
        Assert.Equal(ExitCodes.User, code);
        Assert.DoesNotContain("local ok", output, StringComparison.Ordinal);
        Assert.Contains("remote fail", err, StringComparison.Ordinal);

        // A given path does not depend on the remote name.
        var (_, given, _) = Run(fake, Request(CommandMode.Download, [tmp.Combine("x")], [$"{WS}:{Item}"], dryRun: true));
        Assert.Contains("x.ipynb (will be created)", given, StringComparison.Ordinal);
    }

    [Fact]
    public void Download_IntoFolder_UsesRemoteNames()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = tmp.Combine("out") + "\\";
        var (dry, dryOut, _) = Run(fake, Request(CommandMode.Download, [folder], [$"{WS}:{Item}"], dryRun: true));
        Assert.Equal(ExitCodes.Ok, dry);
        Assert.Contains("NB.ipynb (will be created)", dryOut, StringComparison.Ordinal);
        Assert.False(Directory.Exists(folder));

        var (code, _, _) = Run(
            fake, Request(CommandMode.Download, [folder], [$"{WS}:{Item},{Item2}"], manifest: tmp.Combine("plan")));
        Assert.Equal(ExitCodes.Ok, code);
        Assert.True(File.Exists(tmp.Combine("out/NB.ipynb")));
        Assert.True(File.Exists(tmp.Combine("out/NB (2).ipynb")));
        var data = JsonNode.Parse(File.ReadAllText(tmp.Combine("plan.ftdep")))!;
        Assert.Equal("out/NB.ipynb", data["entries"]![0]!["file"]!.GetValue<string>().Replace('\\', '/'));

        // A manifest file names the artifact, even with a trailing separator.
        var edited = File.ReadAllText(tmp.Combine("plan.ftdep")).Replace("NB.ipynb\"", "NB.ipynb/\"", StringComparison.Ordinal);
        File.WriteAllText(tmp.Combine("plan.ftdep"), edited);
        var (loaded, loadedOut, _) = Run(fake, Request(CommandMode.Download, dryRun: true, manifest: tmp.Combine("plan")));
        Assert.Equal(ExitCodes.Ok, loaded);
        Assert.Contains("NB.ipynb (will be overwritten)", loadedOut, StringComparison.Ordinal);
    }

    [Fact]
    public void DryRun_DownloadFolder_NeedsKnownItem()
    {
        using var tmp = new TempDir();
        var folder = tmp.Combine("out") + "\\";
        var (code, _, err) = Run(new Fake(), Request(CommandMode.Download, [folder], dryRun: true));
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("--origin", err, StringComparison.Ordinal);

        var (_, output, _) = Run(
            new Fake { MissingItems = true }, Request(CommandMode.Download, [folder], [$"{WS}:{Item}"], dryRun: true));
        Assert.DoesNotContain("local ok", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DryRun_WithManifest_WritesFile()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var (code, _, _) = Run(fake, Request(CommandMode.Deploy, [WS], [Notebook(tmp)], dryRun: true, manifest: tmp.Combine("plan")));
        Assert.Equal(ExitCodes.Ok, code);
        var data = JsonNode.Parse(File.ReadAllText(tmp.Combine("plan.ftdep")))!;
        Assert.Equal("demo", data["entries"]![0]!["displayName"]!.GetValue<string>());
    }

    [Fact]
    public void Compare_IdenticalExitsOkAndDiffExitsOne()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var nb = Notebook(tmp);
        fake.Remote = JsonNode.Parse(File.ReadAllText(nb))!.AsObject();
        var (same, sameOut, _) = Run(fake, Request(CommandMode.Compare, [$"{WS}:{Item}"], [nb]));
        Assert.Equal(ExitCodes.Ok, same);
        Assert.StartsWith("REMOTE", sameOut, StringComparison.Ordinal);
        Assert.Contains("identical", sameOut, StringComparison.Ordinal);

        fake.Remote = JsonNode.Parse(File.ReadAllText(Notebook(tmp, "other.ipynb", "x = 2\n")))!.AsObject();
        var (diff, diffOut, _) = Run(fake, Request(CommandMode.Compare, [$"{WS}:{Item}"], [nb]));
        Assert.Equal(ExitCodes.User, diff);
        Assert.Contains("differences", diffOut, StringComparison.Ordinal);
        Assert.Contains("modified /cells/0/source:", diffOut, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadOnly_BlocksDeleteButAllowsDryRun()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        Func<string, string?> readOnly = name => name == "FABRIC_TOOLS_READONLY" ? "1" : null;
        var (blocked, _, err) = Run(fake, Request(CommandMode.Delete, [$"{WS}:{Item}"], getEnv: readOnly));
        Assert.Equal(ExitCodes.User, blocked);
        Assert.Contains("FABRIC_TOOLS_READONLY", err, StringComparison.Ordinal);
        Assert.Empty(fake.Http.Requests);

        var (allowed, _, allowedErr) = Run(fake, Request(CommandMode.Deploy, origins: [Notebook(tmp)], dryRun: true, getEnv: readOnly));
        Assert.Equal(ExitCodes.Ok, allowed);
        Assert.DoesNotContain("FABRIC_TOOLS_READONLY", allowedErr, StringComparison.Ordinal);
    }

    // --- notebook CLI (tests/test_cli_help.py, tests/test_readonly.py) ---

    private static (int Code, string Output) Cli(params string[] args)
    {
        var output = new StringWriter();
        using var scope = new ConsoleScope();
        var code = CliApp.Invoke(args, output, output, NoEnv);
        return (code, Plain(output + scope.Out.Output + scope.Err.Output));
    }

    [Fact]
    public void Cli_DeployHelpListsRemapOnlyOnDeploy()
    {
        var (code, deploy) = Cli("notebook", "deploy", "--help");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("--remap", deploy, StringComparison.Ordinal);
        Assert.Contains("-r", deploy, StringComparison.Ordinal);
        foreach (var command in new[] { "download", "compare", "delete" })
        {
            var (otherCode, other) = Cli("notebook", command, "--help");
            Assert.Equal(ExitCodes.Ok, otherCode);
            Assert.DoesNotContain("--remap", other, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Cli_CompareHelpShowsIncludeOutputsDefault()
    {
        var (_, help) = Cli("notebook", "compare", "--help");
        Assert.Contains("--include-outputs", help, StringComparison.Ordinal);
        Assert.Contains("[default: True]", help, StringComparison.Ordinal);
        Assert.DoesNotContain("--silent", help, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_NotebookDeleteHelp()
    {
        var (code, help) = Cli("notebook", "delete", "--help");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Soft-delete", help, StringComparison.Ordinal);
        Assert.DoesNotContain("-o  ", help, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_OptionHelpBuilders()
    {
        Assert.Equal("Skip confirmation prompts.", SyncOptions.OptionHelp("Skip confirmation prompts."));
        Assert.Equal("(deploy only) JSON remap file.", SyncOptions.OptionHelp("JSON remap file.", when: "deploy only"));
        Assert.Equal(
            "(required without -m or -d) Remote workspace:artifact.",
            SyncOptions.ConditionalRequiredHelp("Remote workspace:artifact."));
        Assert.Equal(
            "(required without -m/-o or -d) Origin path.",
            SyncOptions.ConditionalRequiredHelp("Origin path.", without: "-m/-o or -d"));
        Assert.Equal("[metavar]workspace:artifact[/metavar]", FabricTools.Cli.Help.HelpProse.Metavar("workspace:artifact"));
        Assert.Contains("[metavar]workspace:artifact[/metavar]", SyncOptions.TargetCompareHelp, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_RepeatedOptionsTakeOneValueEach()
    {
        var (code, output) = Cli("notebook", "deploy", "-d", "-o", "missing.ipynb", "-t", "a", "b");
        Assert.Equal(CliApp.UsageErrorCode, code);
        Assert.Contains("Got unexpected extra argument(s) (b)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_ReadOnlyAllowsFileOnlyDeployDryRun()
    {
        using var tmp = new TempDir();
        var nb = tmp.Write("n.ipynb", EmptyNotebook);
        NotebookCommand.GetEnv = name => name == "FABRIC_TOOLS_READONLY" ? "1" : null;
        try
        {
            var (code, output) = Cli("notebook", "deploy", "-d", "-o", nb);
            Assert.Equal(ExitCodes.Ok, code);
            Assert.Contains("local ok:", output, StringComparison.Ordinal);
            Assert.DoesNotContain("FABRIC_TOOLS_READONLY", output, StringComparison.Ordinal);

            var (blocked, blockedOutput) = Cli("notebook", "delete", "-s", "-t", $"{WS}:{Item}");
            Assert.Equal(ExitCodes.User, blocked);
            Assert.Contains("FABRIC_TOOLS_READONLY", blockedOutput, StringComparison.Ordinal);
        }
        finally
        {
            NotebookCommand.GetEnv = null;
        }
    }
}
