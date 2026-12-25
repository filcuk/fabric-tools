using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Kinds.OrgApp;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;

namespace FabricTools.Tests;

/// <summary>Org App definition, ops, compare, dry-run and confirm (ports tests/test_org_app_*.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class OrgAppTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string App = "22222222-2222-2222-2222-222222222222";
    private const string Origin = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Created = "99999999-9999-9999-9999-999999999999";

    private static string DefinitionJson(string title = "Home") =>
        $$"""{"$schema":"https://developer.microsoft.com/json-schemas/fabric/item/orgApp/definition/1.0.0/schema.json","elements":[{"type":"page","title":"{{title}}"}]}""";

    private static JsonObject Part(string path, string text) => new()
    {
        ["path"] = path,
        ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        ["payloadType"] = "InlineBase64",
    };

    private static JsonObject Definition(string title = "Home", bool withPlatform = false)
    {
        var parts = new JsonArray(Part("definition.json", DefinitionJson(title)));
        if (withPlatform)
        {
            parts.Add(Part(".platform", """{"config":{"logicalId":"remote"}}"""));
        }

        return new JsonObject { ["parts"] = parts };
    }

    private static string WriteFolder(TempDir tmp, string relative, string title = "Home", bool withPlatform = false, string? json = null)
    {
        tmp.Write($"{relative}/definition.json", json ?? DefinitionJson(title));
        if (withPlatform)
        {
            tmp.Write($"{relative}/.platform", """{"config":{"logicalId":"local"}}""");
        }

        return tmp.Combine(relative);
    }

    /// <summary>Fabric fake: getDefinition per item, create via /items, updateDefinition, delete.</summary>
    private sealed class Fake
    {
        public Fake()
        {
            Http = new MockHttp(Handle);
            Client = Http.Fabric();
        }

        public Dictionary<string, JsonObject> Definitions { get; } = new() { [App] = Definition(), [Origin] = Definition("Origin") };

        public MockHttp Http { get; }

        public FabricClient Client { get; }

        public JsonNode? LastCreate { get; private set; }

        public SeenRequest? LastUpdate { get; private set; }

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (request.Method == HttpMethod.Get && path.Contains("/items/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["displayName"] = "Sales App", ["type"] = "OrgApp" });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "Dev" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/orgApps/", path, StringComparison.Ordinal);
                return MockHttp.Respond(200, new JsonObject { ["definition"] = Definitions[path.Split('/')[^2]].DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/items", StringComparison.Ordinal))
            {
                LastCreate = request.Json;
                return MockHttp.Respond(201, new JsonObject { ["id"] = Created, ["type"] = "OrgApp" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                LastUpdate = request;
                return MockHttp.Respond(200);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    // --- definition (tests/test_org_app_definition.py) ---

    [Fact]
    public void DetectSuffixAndBareFolder()
    {
        using var tmp = new TempDir();
        Assert.Equal(tmp.Combine("myApp.OrgApp"), OrgAppDefinition.DetectPath(tmp.Combine("myApp")));
        var bare = WriteFolder(tmp, "bare");
        Assert.Equal(bare, OrgAppDefinition.DetectPath(bare));
        Assert.Equal("myApp", OrgAppDefinition.DisplayNameFromPath("myApp.orgapp"));
    }

    [Theory]
    [InlineData("""{"title":"x"}""", ": missing list 'elements'")]
    [InlineData("""{"elements":{}}""", ": missing list 'elements'")]
    [InlineData("""{"elements":[],"$schema":1}""", ": '$schema' must be a string when present")]
    [InlineData("[]", ": expected a JSON object")]
    public void ValidateRejectsBadDefinitions(string json, string suffix)
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "Bad.OrgApp", json: json);
        Assert.EndsWith(suffix, Assert.Throws<OrgAppDefinitionException>(() => OrgAppDefinition.ValidateLocal(folder)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackUnpackRoundTripIgnoresUnknownParts()
    {
        using var tmp = new TempDir();
        var definition = OrgAppDefinition.PackDefinition(WriteFolder(tmp, "Sales.OrgApp", withPlatform: true));
        Assert.True(OrgAppDefinition.DefinitionHasPlatform(definition));
        definition["parts"]!.AsArray().Add(Part("extra.txt", "x"));
        var output = OrgAppDefinition.UnpackDefinition(definition, tmp.Combine("Restored.OrgApp"));
        Assert.Equal([".platform", "definition.json"], Directory.EnumerateFiles(output).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(
            "Definition is missing required part: definition.json",
            Assert.Throws<OrgAppDefinitionException>(() => OrgAppDefinition.UnpackDefinition(new JsonObject { ["parts"] = new JsonArray(Part(".platform", "{}")) }, output)).Message);
    }

    [Fact]
    public void DiffTextMatchesPython()
    {
        foreach (var node in Golden.Load("org_app/diff_cases.json")["texts"]!.AsArray())
        {
            Assert.Equal(node!["text"]!.GetValue<string>(), OrgAppDefinition.DefinitionToDiffText(node["definition"]!.AsObject()));
        }
    }

    // --- ops (tests/test_org_app_ops.py) ---

    [Fact]
    public void DownloadWritesFolder()
    {
        using var tmp = new TempDir();
        var result = OrgAppOps.Download(new Fake().Client, new WorkItem(new Target(WS, App), tmp.Combine("myApp")));
        Assert.True(result.Ok, result.Message);
        Assert.True(File.Exists(tmp.Combine("myApp.OrgApp/definition.json")));
    }

    [Fact]
    public void CreateUsesTypeFolderNameOrOriginName()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        Assert.True(OrgAppOps.Deploy(fake.Client, new WorkItem(new Target(WS), WriteFolder(tmp, "Sales.OrgApp"))).Ok);
        Assert.Equal("Sales", fake.LastCreate!["displayName"]!.GetValue<string>());
        Assert.Equal("OrgApp", fake.LastCreate["type"]!.GetValue<string>());
        Assert.Equal(
            "created Sales App (9999999) from origin Sales App (aaaaaaa)",
            OrgAppOps.Deploy(fake.Client, new WorkItem(new Target(WS), null, new Target(WS, Origin))).Message);
    }

    [Fact]
    public void OverwritePlatformControlsUpdateMetadata()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        Assert.True(OrgAppOps.Deploy(fake.Client, new WorkItem(new Target(WS, App), WriteFolder(tmp, "A.OrgApp", withPlatform: true))).Ok);
        Assert.Equal("?updateMetadata=true", fake.LastUpdate!.Uri.Query);
        Assert.True(OrgAppOps.Deploy(fake.Client, new WorkItem(new Target(WS, App), WriteFolder(tmp, "B.OrgApp"))).Ok);
        Assert.Equal(string.Empty, fake.LastUpdate!.Uri.Query);
    }

    [Fact]
    public void DeleteUsesOrgAppsEndpointAndRequiresItemId()
    {
        var fake = new Fake();
        Assert.True(OrgAppOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS, App), null)])[0].Ok);
        Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Delete && r.Path.EndsWith($"/{WS}/orgApps/{App}", StringComparison.Ordinal));
        Assert.False(OrgAppOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS), null)])[0].Ok);
    }

    // --- compare (tests/test_org_app_compare.py) ---

    [Fact]
    public void CompareIgnoresPlatformAndReportsDiff()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[App] = Definition(withPlatform: true);
        var same = OrgAppOps.Compare(fake.Client, new WorkItem(new Target(WS, App), WriteFolder(tmp, "Same.OrgApp", withPlatform: true)));
        Assert.True(same.Ok && same.Identical, same.Error);

        var diff = OrgAppOps.Compare(fake.Client, new WorkItem(new Target(WS, App), WriteFolder(tmp, "Other.OrgApp", "Changed")));
        Assert.True(diff.Ok && !diff.Identical);
        Assert.Contains("-      \"title\": \"Home\",\n+      \"title\": \"Changed\",\n", diff.DiffText, StringComparison.Ordinal);

        var origin = OrgAppOps.Compare(fake.Client, new WorkItem(new Target(WS, App), null, new Target(WS, Origin)));
        Assert.StartsWith($"--- target:{WS}:{App}\n+++ origin:{WS}:{Origin}\n", origin.DiffText, StringComparison.Ordinal);
    }

    // --- dry-run and confirm ---

    [Fact]
    public void DryRunLocalAndRemote()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "Sales.OrgApp");
        using var scope = new ConsoleScope();
        var code = OrgAppSync.RunOrgAppCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [$"{WS}:{App}"], OriginValues = [folder], DryRun = true, GetEnv = _ => null },
            () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("(OrgApp folder)", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target org-app 'Sales App' (2222222) [deploy]", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfirmCreateNamesOrgApp()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "Sales.OrgApp");
        using var scope = new ConsoleScope("n\n");
        var code = OrgAppSync.RunOrgAppCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [WS], OriginValues = [folder], GetEnv = _ => null },
            () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains(
            $"About to create Org App(s):\n  - 'Sales' in Dev (1111111) from `{Display.DisplayFormat.FormatLocalPath(folder)}`\nAre you sure? [y/N]: ",
            output,
            StringComparison.Ordinal);
        Assert.Null(fake.LastCreate);
    }
}
