using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Kinds.VariableLibrary;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;

namespace FabricTools.Tests;

/// <summary>Variable Library definition, ops, compare, dry-run and confirm (ports tests/test_variable_library_*.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class VariableLibraryTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Lib = "22222222-2222-2222-2222-222222222222";
    private const string Origin = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Created = "99999999-9999-9999-9999-999999999999";
    private const string Variables = """{"variables":[{"name":"lakehouse","type":"String","value":"dev"}]}""";
    private const string Settings = """{"valueSetsOrder":["Test"]}""";

    private static JsonObject Part(string path, string text) => new()
    {
        ["path"] = path,
        ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        ["payloadType"] = "InlineBase64",
    };

    private static JsonObject Definition(string testValue = "test", bool withPlatform = false, string valueSetDir = "valueSets")
    {
        var parts = new JsonArray(
            Part("variables.json", Variables),
            Part("settings.json", Settings),
            Part($"{valueSetDir}/Test.json", $$"""{"name":"Test","variableOverrides":[{"name":"lakehouse","value":"{{testValue}}"}]}"""));
        if (withPlatform)
        {
            parts.Add(Part(".platform", """{"config":{"logicalId":"remote"}}"""));
        }

        return new JsonObject { ["parts"] = parts };
    }

    private static string WriteFolder(TempDir tmp, string relative, string testValue = "test", bool withPlatform = false, string valueSetDir = "valueSets")
    {
        tmp.Write($"{relative}/variables.json", Variables);
        tmp.Write($"{relative}/settings.json", Settings);
        tmp.Write($"{relative}/{valueSetDir}/Test.json", $$"""{"variableOverrides":[{"value":"{{testValue}}","name":"lakehouse"}],"name":"Test"}""");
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

        public Dictionary<string, JsonObject> Definitions { get; } = new() { [Lib] = Definition(), [Origin] = Definition("origin") };

        public MockHttp Http { get; }

        public FabricClient Client { get; }

        public JsonNode? LastCreate { get; private set; }

        public SeenRequest? LastUpdate { get; private set; }

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (request.Method == HttpMethod.Get && path.Contains("/items/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["displayName"] = "Config", ["type"] = "VariableLibrary" });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "Dev" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/variableLibraries/", path, StringComparison.Ordinal);
                return MockHttp.Respond(200, new JsonObject { ["definition"] = Definitions[path.Split('/')[^2]].DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/items", StringComparison.Ordinal))
            {
                LastCreate = request.Json;
                return MockHttp.Respond(201, new JsonObject { ["id"] = Created, ["type"] = "VariableLibrary" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                LastUpdate = request;
                return MockHttp.Respond(200);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    // --- definition (tests/test_variable_library_definition.py) ---

    [Fact]
    public void DetectSuffixBareAndDisplayName()
    {
        using var tmp = new TempDir();
        Assert.Equal(tmp.Combine("Config.VariableLibrary"), VariableLibraryDefinition.DetectPath(tmp.Combine("Config")));
        Assert.Equal(tmp.Combine("x.variablelibrary"), VariableLibraryDefinition.DetectPath(tmp.Combine("x.variablelibrary")));
        var bare = WriteFolder(tmp, "bare");
        Assert.Equal(bare, VariableLibraryDefinition.DetectPath(bare));
        Assert.Equal("Config", VariableLibraryDefinition.DisplayNameFromPath("Config.variableLibrary"));
    }

    [Fact]
    public void ValidateRequiresBothObjectFiles()
    {
        using var tmp = new TempDir();
        tmp.Write("Config.VariableLibrary/variables.json", "{}");
        var folder = tmp.Combine("Config.VariableLibrary");
        Assert.Equal(
            $"Variable Library folder is missing 'settings.json': {folder}",
            Assert.Throws<VariableLibraryDefinitionException>(() => VariableLibraryDefinition.ValidateLocal(folder)).Message);
        tmp.Write("Config.VariableLibrary/settings.json", "[]");
        Assert.EndsWith(
            "settings.json: expected a JSON object",
            Assert.Throws<VariableLibraryDefinitionException>(() => VariableLibraryDefinition.ValidateLocal(folder)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PackNormalizesLegacyValueSetAndRoundTrips()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "Config.VariableLibrary", withPlatform: true, valueSetDir: "valueSet");
        tmp.Write("Config.VariableLibrary/valueSet/notes.txt", "ignored");
        var definition = VariableLibraryDefinition.PackDefinition(folder);
        Assert.Equal(
            ["variables.json", "settings.json", "valueSets/Test.json", ".platform"],
            definition["parts"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()));

        var output = tmp.Combine("Restored.VariableLibrary");
        tmp.Write("Restored.VariableLibrary/valueSet/Old.json", "{}");
        VariableLibraryDefinition.UnpackDefinition(definition, output);
        Assert.False(Directory.Exists(Path.Combine(output, "valueSet")));
        Assert.True(File.Exists(Path.Combine(output, "valueSets", "Test.json")));

        tmp.Write("Config.VariableLibrary/valueSets/test.json", "{}");
        Assert.Contains(
            "duplicate Variable Library value set after normalization: valueSets/",
            Assert.Throws<VariableLibraryDefinitionException>(() => VariableLibraryDefinition.PackDefinition(folder)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void UnpackAcceptsLegacyRemotePathAndRequiresParts()
    {
        using var tmp = new TempDir();
        var output = VariableLibraryDefinition.UnpackDefinition(Definition(valueSetDir: "valueSet"), tmp.Combine("Out.VariableLibrary"));
        Assert.True(File.Exists(Path.Combine(output, "valueSets", "Test.json")));
        var missing = new JsonObject { ["parts"] = new JsonArray(Part("variables.json", "{}")) };
        Assert.Equal(
            "Definition is missing required part: settings.json",
            Assert.Throws<VariableLibraryDefinitionException>(() => VariableLibraryDefinition.UnpackDefinition(missing, output)).Message);
    }

    [Fact]
    public void DiffTextMatchesPython()
    {
        foreach (var node in Golden.Load("variable_library/diff_cases.json")["texts"]!.AsArray())
        {
            Assert.Equal(node!["text"]!.GetValue<string>(), VariableLibraryDefinition.DefinitionToDiffText(node["definition"]!.AsObject()));
        }
    }

    // --- ops (tests/test_variable_library_ops.py) ---

    [Fact]
    public void DownloadWritesFolder()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = VariableLibraryOps.Download(fake.Client, new WorkItem(new Target(WS, Lib), tmp.Combine("Config")));
        Assert.True(result.Ok, result.Message);
        Assert.True(File.Exists(tmp.Combine("Config.VariableLibrary/valueSets/Test.json")));
    }

    [Fact]
    public void CreateUsesTypeFolderNameOrOriginName()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        Assert.True(VariableLibraryOps.Deploy(fake.Client, new WorkItem(new Target(WS), WriteFolder(tmp, "Config.VariableLibrary"))).Ok);
        Assert.Equal("Config", fake.LastCreate!["displayName"]!.GetValue<string>());
        Assert.Equal("VariableLibrary", fake.LastCreate["type"]!.GetValue<string>());

        var fromOrigin = VariableLibraryOps.Deploy(fake.Client, new WorkItem(new Target(WS), null, new Target(WS, Origin)));
        Assert.Equal("created Config (9999999) from origin Config (aaaaaaa)", fromOrigin.Message);
    }

    [Fact]
    public void OverwritePlatformControlsUpdateMetadata()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        Assert.True(VariableLibraryOps.Deploy(fake.Client, new WorkItem(new Target(WS, Lib), WriteFolder(tmp, "A.VariableLibrary", withPlatform: true))).Ok);
        Assert.Equal("?updateMetadata=true", fake.LastUpdate!.Uri.Query);
        Assert.True(VariableLibraryOps.Deploy(fake.Client, new WorkItem(new Target(WS, Lib), WriteFolder(tmp, "B.VariableLibrary"))).Ok);
        Assert.Equal(string.Empty, fake.LastUpdate!.Uri.Query);
    }

    [Fact]
    public void DeleteUsesVariableLibrariesEndpoint()
    {
        var fake = new Fake();
        Assert.True(VariableLibraryOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS, Lib), null)])[0].Ok);
        Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Delete && r.Path.EndsWith($"/{WS}/variableLibraries/{Lib}", StringComparison.Ordinal));
    }

    // --- compare (tests/test_variable_library_compare.py) ---

    [Fact]
    public void CompareIgnoresPlatformAndKeyOrder()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Definitions[Lib] = Definition(withPlatform: true);
        var same = VariableLibraryOps.Compare(fake.Client, new WorkItem(new Target(WS, Lib), WriteFolder(tmp, "Same.VariableLibrary", withPlatform: true)));
        Assert.True(same.Ok && same.Identical, same.Error);

        var diff = VariableLibraryOps.Compare(fake.Client, new WorkItem(new Target(WS, Lib), WriteFolder(tmp, "Other.VariableLibrary", "prod")));
        Assert.True(diff.Ok && !diff.Identical);
        Assert.Contains("-      \"value\": \"test\"\n+      \"value\": \"prod\"\n", diff.DiffText, StringComparison.Ordinal);
    }

    [Fact]
    public void CompareOriginToTarget()
    {
        var result = VariableLibraryOps.Compare(new Fake().Client, new WorkItem(new Target(WS, Lib), null, new Target(WS, Origin)));
        Assert.True(result.Ok && !result.Identical);
        Assert.StartsWith($"--- target:{WS}:{Lib}\n+++ origin:{WS}:{Origin}\n", result.DiffText, StringComparison.Ordinal);
    }

    // --- dry-run and confirm ---

    [Fact]
    public void DryRunLocalAndRemote()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "Config.VariableLibrary");
        using var scope = new ConsoleScope();
        var code = VariableLibrarySync.RunVariableLibraryCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [$"{WS}:{Lib}"], OriginValues = [folder], DryRun = true, GetEnv = _ => null },
            () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("(VariableLibrary folder)", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target variable-library 'Config' (2222222) [deploy]", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfirmDeleteNamesVariableLibrary()
    {
        var fake = new Fake();
        using var scope = new ConsoleScope("n\n");
        var code = VariableLibrarySync.RunVariableLibraryCommand(
            new SyncRequest { Mode = CommandMode.Delete, TargetValues = [$"{WS}:{Lib}"], GetEnv = _ => null },
            () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains(
            "About to delete remote Variable Library item(s):\n  - Config (2222222, type=VariableLibrary) in Dev (1111111)\nAre you sure? [y/N]: ",
            output,
            StringComparison.Ordinal);
        Assert.DoesNotContain(fake.Http.Requests, r => r.Method == HttpMethod.Delete);
    }
}
