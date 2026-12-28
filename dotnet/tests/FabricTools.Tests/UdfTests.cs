using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Kinds.Udf;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;

namespace FabricTools.Tests;

/// <summary>User Data Function definition, ops, compare, auth and dry-run (ports tests/test_udf_*.py and udf cases elsewhere).</summary>
[Collection(SerialConsoleTests.Name)]
public class UdfTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Item = "22222222-2222-2222-2222-222222222222";
    private const string Origin = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Created = "99999999-9999-9999-9999-999999999999";

    private static JsonObject DefinitionJson(JsonArray? connected = null) => new()
    {
        ["runtime"] = "PYTHON",
        ["connectedDataSources"] = connected ?? [],
        ["functions"] = new JsonArray(new JsonObject { ["name"] = "hello", ["description"] = string.Empty, ["isPublicEndpointEnabled"] = true }),
        ["libraries"] = new JsonObject { ["public"] = new JsonArray(), ["private"] = new JsonArray() },
    };

    private static JsonArray Connections(string alias) => [new JsonObject { ["alias"] = alias, ["connectionId"] = $"{alias}-id" }];

    private static JsonObject Part(string path, string text) => new()
    {
        ["path"] = path,
        ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        ["payloadType"] = "InlineBase64",
    };

    private static JsonObject Definition(JsonArray? connected = null, string app = "print('hello')\n") => new()
    {
        ["parts"] = new JsonArray(
            Part("definition.json", DefinitionJson(connected).ToJsonString()),
            Part("function_app.py", app),
            Part("resources/functions.json", "{}")),
    };

    private static string WriteFolder(TempDir tmp, string relative, JsonArray? connected = null, bool aliases = false, bool withPlatform = false)
    {
        tmp.Write($"{relative}/{(aliases ? "definitions.json" : "definition.json")}", DefinitionJson(connected).ToJsonString());
        tmp.Write($"{relative}/{(aliases ? "function-app.py" : "function_app.py")}", "print('hello')\n");
        tmp.Write($"{relative}/resources/functions.json", "{}");
        if (withPlatform)
        {
            tmp.Write($"{relative}/.platform", """{"metadata":{"type":"UserDataFunction","displayName":"Helpers"}}""");
        }

        return tmp.Combine(relative);
    }

    private static JsonNode? SentDefinitionJson(JsonNode? definition)
    {
        var part = definition!["parts"]!.AsArray().First(p => p!["path"]!.GetValue<string>() == "definition.json")!;
        return JsonNode.Parse(Convert.FromBase64String(part["payload"]!.GetValue<string>()));
    }

    /// <summary>Fabric fake: typed UDF GET, getDefinition, typed create, updateDefinition, delete.</summary>
    private sealed class Fake
    {
        public Fake()
        {
            Http = new MockHttp(Handle);
            Client = Http.Fabric();
        }

        public Dictionary<string, JsonObject> Definitions { get; } = new()
        {
            [Item] = Definition(Connections("target")),
            [Origin] = Definition(Connections("origin"), "print('origin')\n"),
        };

        public MockHttp Http { get; }

        public FabricClient Client { get; }

        public SeenRequest? LastCreate { get; private set; }

        public SeenRequest? LastUpdate { get; private set; }

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (request.Method == HttpMethod.Get && (path.Contains("/userDataFunctions/", StringComparison.Ordinal) || path.Contains("/items/", StringComparison.Ordinal)))
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["displayName"] = "Helpers", ["type"] = "UserDataFunction" });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "Dev" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/userDataFunctions/", path, StringComparison.Ordinal);
                var id = path.Split('/')[^2];
                return Definitions.TryGetValue(id, out var definition)
                    ? MockHttp.Respond(200, new JsonObject { ["definition"] = definition.DeepClone() })
                    : MockHttp.Respond(404, new JsonObject { ["errorCode"] = "ItemNotFound", ["message"] = "missing" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/userDataFunctions", StringComparison.Ordinal))
            {
                LastCreate = request;
                return MockHttp.Respond(201, new JsonObject { ["id"] = Created, ["displayName"] = "Helpers" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/userDataFunctions/", path, StringComparison.Ordinal);
                LastUpdate = request;
                return MockHttp.Respond(200);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    // --- definition (tests/test_udf_definition.py) ---

    [Fact]
    public void PackUnpackRoundTripKeepsNestedPaths()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "Helpers.UserDataFunction", withPlatform: true);
        tmp.Write("Helpers.UserDataFunction/privateLibraries/b.whl", "B");
        tmp.Write("Helpers.UserDataFunction/privateLibraries/A.whl", "A");
        tmp.Write("Helpers.UserDataFunction/privateLibraries/c.whlx", "ignored");
        var definition = UdfDefinition.PackDefinition(folder);
        Assert.True(UdfDefinition.DefinitionHasPlatform(definition));
        Assert.Equal(
            ["definition.json", "function_app.py", "resources/functions.json", ".platform", "privateLibraries/A.whl", "privateLibraries/b.whl"],
            definition["parts"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()));

        var output = UdfDefinition.UnpackDefinition(definition, tmp.Combine("Restored"));
        Assert.Equal(tmp.Combine("Restored.UserDataFunction"), output);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(output, "resources", "functions.json")));
        Assert.Equal("A", File.ReadAllText(Path.Combine(output, "privateLibraries", "A.whl")));
    }

    [Fact]
    public void PackAcceptsGitAliasFileNames()
    {
        using var tmp = new TempDir();
        var definition = UdfDefinition.PackDefinition(WriteFolder(tmp, "Alias.UserDataFunction", aliases: true));
        Assert.Equal(
            ["definition.json", "function_app.py", "resources/functions.json"],
            definition["parts"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()));
    }

    [Fact]
    public void MissingRequiredPartAndDetect()
    {
        using var tmp = new TempDir();
        tmp.Write("Broken.UserDataFunction/definition.json", "{}");
        var exc = Assert.Throws<UdfDefinitionException>(() => UdfDefinition.ValidateLocal(tmp.Combine("Broken.UserDataFunction")));
        Assert.Equal($"UDF folder is missing 'function_app.py': {tmp.Combine("Broken.UserDataFunction")}", exc.Message);

        Directory.CreateDirectory(tmp.Combine("empty"));
        Assert.Equal(tmp.Combine("empty.UserDataFunction"), UdfDefinition.DetectPath(tmp.Combine("empty")));
        var bare = WriteFolder(tmp, "bare");
        Assert.Equal(bare, UdfDefinition.DetectPath(bare));
        Assert.Equal("Helpers", UdfDefinition.DisplayNameFromPath("Helpers.UserDataFunction"));
        Assert.Equal("my", UdfDefinition.DisplayNameFromPath("my.folder"));
    }

    [Fact]
    public void ConnectedDataSourcesHelpers()
    {
        var (merged, preserved) = UdfDefinition.MergeRemoteConnections(DefinitionJson(Connections("src")), DefinitionJson(Connections("remote")));
        Assert.True(preserved);
        Assert.Equal("remote", merged["connectedDataSources"]![0]!["alias"]!.GetValue<string>());
        var (_, none) = UdfDefinition.MergeRemoteConnections(DefinitionJson(), new JsonObject());
        Assert.False(none);
        var (nonList, kept) = UdfDefinition.MergeRemoteConnections(DefinitionJson(Connections("src")), new JsonObject { ["connectedDataSources"] = "x" });
        Assert.True(kept);
        Assert.Empty(nonList["connectedDataSources"]!.AsArray());

        var source = DefinitionJson(Connections("src"));
        Assert.Empty(UdfDefinition.StripConnectedDataSources(source)["connectedDataSources"]!.AsArray());
        Assert.Single(source["connectedDataSources"]!.AsArray());
    }

    [Fact]
    public void ReplaceDefinitionJsonRoundTrip()
    {
        var updated = DefinitionJson(Connections("new"));
        updated["note"] = "é";
        var replaced = UdfDefinition.ReplaceDefinitionJson(Definition(), updated);
        Assert.Equal(3, replaced["parts"]!.AsArray().Count);
        Assert.Equal("new", UdfDefinition.DefinitionJson(replaced)["connectedDataSources"]![0]!["alias"]!.GetValue<string>());
        var raw = Encoding.UTF8.GetString(Convert.FromBase64String(replaced["parts"]![0]!["payload"]!.GetValue<string>()));
        Assert.StartsWith("{\n  \"runtime\": \"PYTHON\",", raw, StringComparison.Ordinal);
        Assert.EndsWith("\"note\": \"é\"\n}", raw, StringComparison.Ordinal);

        var noJson = new JsonObject { ["parts"] = new JsonArray(Part("function_app.py", "x")) };
        Assert.Equal("definition.json", UdfDefinition.ReplaceDefinitionJson(noJson, updated)["parts"]![0]!["path"]!.GetValue<string>());
        Assert.Equal("Definition is missing part 'definition.json'", Assert.Throws<UdfDefinitionException>(() => UdfDefinition.DefinitionJson(noJson)).Message);
    }

    [Fact]
    public void DiffTextMatchesPython()
    {
        foreach (var node in Golden.Load("udf/diff_cases.json")["texts"]!.AsArray())
        {
            var payloads = node!["payloads"]!.AsObject().ToDictionary(kv => kv.Key, kv => Convert.FromBase64String(kv.Value!.GetValue<string>()));
            Assert.Equal(node["text"]!.GetValue<string>(), UdfDefinition.PayloadsToDiffText(payloads));
        }
    }

    // --- ops (tests/test_udf_ops.py) ---

    [Fact]
    public void DownloadWritesFolder()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = UdfOps.Download(fake.Client, new WorkItem(new Target(WS, Item), tmp.Combine("out")));
        Assert.True(result.Ok, result.Message);
        Assert.True(File.Exists(tmp.Combine("out.UserDataFunction/resources/functions.json")));
    }

    [Fact]
    public void DeployCreateUsesTypedRoute()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = UdfOps.Deploy(fake.Client, new WorkItem(new Target(WS), WriteFolder(tmp, "Helpers.UserDataFunction")));
        Assert.True(result.Ok, result.Message);
        Assert.StartsWith("created Helpers (9999999) from ", result.Message, StringComparison.Ordinal);
        Assert.Equal($"/v1/workspaces/{WS}/userDataFunctions", fake.LastCreate!.Path);
        Assert.Equal("Helpers", fake.LastCreate.Json!["displayName"]!.GetValue<string>());
        Assert.Null(fake.LastCreate.Json["type"]);
    }

    [Fact]
    public void DeployCreateFromOriginUsesTypedGetForName()
    {
        var fake = new Fake();
        var result = UdfOps.Deploy(fake.Client, new WorkItem(new Target(WS), null, new Target(WS, Origin)));
        Assert.True(result.Ok, result.Message);
        Assert.Equal("created Helpers (9999999) from origin Helpers (aaaaaaa)", result.Message);
        Assert.Contains(fake.Http.Requests, r => r.Method == HttpMethod.Get && r.Path.EndsWith($"/userDataFunctions/{Origin}", StringComparison.Ordinal));
    }

    [Fact]
    public void DeployOverwritePreservesRemoteConnections()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "Helpers.UserDataFunction", Connections("local"));
        var result = UdfOps.Deploy(fake.Client, new WorkItem(new Target(WS, Item), folder));
        Assert.True(result.Ok, result.Message);
        Assert.EndsWith(" (preserved remote connectedDataSources)", result.Message, StringComparison.Ordinal);
        Assert.Equal("target", SentDefinitionJson(fake.LastUpdate!.Json!["definition"])!["connectedDataSources"]![0]!["alias"]!.GetValue<string>());
        Assert.Equal(string.Empty, fake.LastUpdate.Uri.Query);
    }

    [Fact]
    public void DeployOverwriteWithoutRemoteKeyKeepsLocalBytes()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[Item] = new JsonObject { ["parts"] = new JsonArray(Part("definition.json", "{}"), Part("function_app.py", "x"), Part("resources/functions.json", "{}")) };
        var folder = WriteFolder(tmp, "Helpers.UserDataFunction", Connections("local"), withPlatform: true);
        var result = UdfOps.Deploy(fake.Client, new WorkItem(new Target(WS, Item), folder));
        Assert.True(result.Ok, result.Message);
        Assert.DoesNotContain("preserved", result.Message, StringComparison.Ordinal);
        var sentPart = fake.LastUpdate!.Json!["definition"]!["parts"]![0]!["payload"]!.GetValue<string>();
        Assert.Equal(File.ReadAllBytes(Path.Combine(folder, "definition.json")), Convert.FromBase64String(sentPart));
        Assert.Equal("?updateMetadata=true", fake.LastUpdate.Uri.Query);
    }

    [Fact]
    public void DeployOriginOverwriteStripsThenPreserves()
    {
        var fake = new Fake();
        var result = UdfOps.Deploy(fake.Client, new WorkItem(new Target(WS, Item), null, new Target(WS, Origin)));
        Assert.True(result.Ok, result.Message);
        var sent = SentDefinitionJson(fake.LastUpdate!.Json!["definition"])!;
        Assert.Equal("target", sent["connectedDataSources"]![0]!["alias"]!.GetValue<string>());

        fake.Definitions[Item] = new JsonObject { ["parts"] = new JsonArray(Part("definition.json", "{}")) };
        var stripped = UdfOps.Deploy(fake.Client, new WorkItem(new Target(WS, Item), null, new Target(WS, Origin)));
        Assert.DoesNotContain("preserved", stripped.Message, StringComparison.Ordinal);
        Assert.Empty(SentDefinitionJson(fake.LastUpdate!.Json!["definition"])!["connectedDataSources"]!.AsArray());
    }

    [Fact]
    public void DeployCreateAppliesGuidMap()
    {
        using var tmp = new TempDir();
        const string src = "cccccccc-cccc-cccc-cccc-cccccccccccc";
        const string dst = "dddddddd-dddd-dddd-dddd-dddddddddddd";
        var folder = WriteFolder(tmp, "Helpers.UserDataFunction");
        tmp.Write("Helpers.UserDataFunction/function_app.py", $"ID = \"{src}\"\n");
        var fake = new Fake();
        var result = UdfOps.Deploy(fake.Client, new WorkItem(new Target(WS), folder), guidMap: new Dictionary<string, string> { [src] = dst });
        Assert.Contains("remapped 1 GUID(s)", result.Message, StringComparison.Ordinal);
        var app = fake.LastCreate!.Json!["definition"]!["parts"]!.AsArray().First(p => p!["path"]!.GetValue<string>() == "function_app.py")!;
        Assert.Contains(dst, Encoding.UTF8.GetString(Convert.FromBase64String(app["payload"]!.GetValue<string>())), StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteUsesTypedRoute()
    {
        var fake = new Fake();
        Assert.True(UdfOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS, Item), null)])[0].Ok);
        Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Delete && r.Path.EndsWith($"/{WS}/userDataFunctions/{Item}", StringComparison.Ordinal));
    }

    // --- compare (tests/test_udf_compare.py) ---

    [Fact]
    public void CompareIdenticalAndDiffers()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[Item] = Definition();
        var same = UdfOps.Compare(fake.Client, new WorkItem(new Target(WS, Item), WriteFolder(tmp, "Helpers.UserDataFunction")));
        Assert.True(same.Ok && same.Identical, same.Error);

        fake.Definitions[Item] = Definition(app: "print('changed')\n");
        var diff = UdfOps.Compare(fake.Client, new WorkItem(new Target(WS, Item), WriteFolder(tmp, "Helpers.UserDataFunction")));
        Assert.True(diff.Ok && !diff.Identical);
        Assert.Contains("-print('changed')\n+print('hello')\n", diff.DiffText, StringComparison.Ordinal);
    }

    // --- auth, dry-run and CLI ---

    [Fact]
    public void ServicePrincipalIsRejectedBeforeAnyRequest()
    {
        var env = new Dictionary<string, string> { ["AZURE_TENANT_ID"] = "t", ["AZURE_CLIENT_ID"] = "c", ["AZURE_CLIENT_SECRET"] = "s" };
        Assert.Throws<UdfAuthException>(() => UdfOps.CheckUserAuth(env.GetValueOrDefault));
        UdfOps.CheckUserAuth(_ => null);

        var fake = new Fake();
        using var scope = new ConsoleScope();
        var code = UdfSync.RunUdfCommand(
            new SyncRequest { Mode = CommandMode.Download, TargetValues = [$"{WS}:{Item}"], Silent = true, GetEnv = env.GetValueOrDefault },
            () => fake.Client);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains("User Data Function APIs require interactive user authentication", scope.Err.Output, StringComparison.Ordinal);
        Assert.Empty(fake.Http.Requests);
    }

    [Fact]
    public void DryRunLocalAndRemote()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "Helpers.UserDataFunction");
        using var scope = new ConsoleScope();
        var code = UdfSync.RunUdfCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [$"{WS}:{Item}"], OriginValues = [folder], DryRun = true, GetEnv = _ => null },
            () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("(UserDataFunction folder)", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target udf 'Helpers' (2222222) [deploy]", output, StringComparison.Ordinal);
        Assert.Null(fake.LastUpdate);
    }

    [Fact]
    public void ConfirmCreateNamesUserDataFunction()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "Helpers.UserDataFunction");
        using var scope = new ConsoleScope("n\n");
        var code = UdfSync.RunUdfCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [WS], OriginValues = [folder], GetEnv = _ => null },
            () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains(
            $"About to create User Data Function(s):\n  - 'Helpers' in Dev (1111111) from `{Display.DisplayFormat.FormatLocalPath(folder)}`\nAre you sure? [y/N]: ",
            output,
            StringComparison.Ordinal);
        Assert.Null(fake.LastCreate);
    }
}
