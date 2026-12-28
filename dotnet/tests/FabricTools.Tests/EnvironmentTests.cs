using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Kinds.Environments;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;

namespace FabricTools.Tests;

/// <summary>Environment definition, ops, compare, dry-run and confirm (ports tests/test_environment_*.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class EnvironmentTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Env = "22222222-2222-2222-2222-222222222222";
    private const string Created = "99999999-9999-9999-9999-999999999999";

    private static JsonObject Part(string path, string text) => new()
    {
        ["path"] = path,
        ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        ["payloadType"] = "InlineBase64",
    };

    private static JsonObject Definition(string runtime = "1.3", bool withPlatform = false)
    {
        var parts = new JsonArray(Part("Setting/Sparkcompute.yml", $"runtime: {runtime}\n"));
        if (withPlatform)
        {
            parts.Add(Part(".platform", """{"config":{"logicalId":"remote"}}"""));
        }

        return new JsonObject { ["parts"] = parts };
    }

    private static string WriteFolder(TempDir tmp, string relative, string runtime = "1.3", bool withPlatform = false)
    {
        tmp.Write($"{relative}/Setting/Sparkcompute.yml", $"runtime: {runtime}\r\n");
        if (withPlatform)
        {
            tmp.Write($"{relative}/.platform", """{"config":{"logicalId":"local"}}""");
        }

        return tmp.Combine(relative);
    }

    /// <summary>Fabric fake: getDefinition, create via /items, updateDefinition, delete.</summary>
    private sealed class Fake
    {
        public Fake()
        {
            Http = new MockHttp(Handle);
            Client = Http.Fabric();
        }

        public JsonObject Remote { get; set; } = Definition();

        public MockHttp Http { get; }

        public FabricClient Client { get; }

        public JsonNode? LastCreate { get; private set; }

        public SeenRequest? LastUpdate { get; private set; }

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            if (request.Method == HttpMethod.Get && path.Contains("/items/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = path.Split('/')[^1], ["displayName"] = "SparkDev", ["type"] = "Environment" });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/workspaces/", StringComparison.Ordinal))
            {
                return MockHttp.Respond(200, new JsonObject { ["displayName"] = "Dev" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                Assert.Contains("/environments/", path, StringComparison.Ordinal);
                return MockHttp.Respond(200, new JsonObject { ["definition"] = Remote.DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/items", StringComparison.Ordinal))
            {
                LastCreate = request.Json;
                return MockHttp.Respond(201, new JsonObject { ["id"] = Created, ["type"] = "Environment" });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/updateDefinition", StringComparison.Ordinal))
            {
                LastUpdate = request;
                return MockHttp.Respond(200);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    // --- definition (tests/test_environment_definition.py) ---

    [Fact]
    public void DetectSuffixAndBareFolder()
    {
        using var tmp = new TempDir();
        Assert.Equal(tmp.Combine("SparkDev.Environment"), EnvironmentDefinition.DetectPath(tmp.Combine("SparkDev")));
        Assert.Equal(tmp.Combine("x.environment"), EnvironmentDefinition.DetectPath(tmp.Combine("x.environment")));
        var bare = WriteFolder(tmp, "bare");
        Assert.Equal(bare, EnvironmentDefinition.DetectPath(bare));
        Directory.CreateDirectory(tmp.Combine("libs/Libraries"));
        Assert.Equal(tmp.Combine("libs"), EnvironmentDefinition.DetectPath(tmp.Combine("libs")));
        Assert.Equal("SparkDev", EnvironmentDefinition.DisplayNameFromPath("SparkDev.environment"));
        Assert.Equal("plain", EnvironmentDefinition.DisplayNameFromPath("plain"));
    }

    [Fact]
    public void ValidateRejectsFolderWithoutKnownContent()
    {
        using var tmp = new TempDir();
        tmp.Write("Empty.Environment/notes.txt", "x");
        var exc = Assert.Throws<EnvironmentDefinitionException>(() => EnvironmentDefinition.ValidateLocal(tmp.Combine("Empty.Environment")));
        Assert.StartsWith("Environment folder has no definition content; expected at least one file under Libraries/, ", exc.Message, StringComparison.Ordinal);
        Assert.Equal(
            $"Environment folder not found: {tmp.Combine("Nope.Environment")}",
            Assert.Throws<EnvironmentDefinitionException>(() => EnvironmentDefinition.ValidateLocal(tmp.Combine("Nope.Environment"))).Message);
    }

    [Fact]
    public void PackUnpackRecursiveBinaryRoundTrip()
    {
        using var tmp = new TempDir();
        var folder = WriteFolder(tmp, "SparkDev.Environment", withPlatform: true);
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(tmp.Combine("SparkDev.Environment/Libraries/CustomLibraries")).FullName, "lib.whl"), [0, 1, 2, 255]);
        var definition = EnvironmentDefinition.PackDefinition(folder);
        Assert.True(EnvironmentDefinition.DefinitionHasPlatform(definition));
        Assert.Equal(
            [".platform", "Libraries/CustomLibraries/lib.whl", "Setting/Sparkcompute.yml"],
            definition["parts"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()));
        var output = EnvironmentDefinition.UnpackDefinition(definition, tmp.Combine("Restored.Environment"));
        Assert.Equal(new byte[] { 0, 1, 2, 255 }, File.ReadAllBytes(Path.Combine(output, "Libraries", "CustomLibraries", "lib.whl")));
    }

    [Fact]
    public void UnpackRejectsUnrecognizedParts()
    {
        var definition = new JsonObject { ["parts"] = new JsonArray(Part("other.txt", "x")) };
        Assert.Equal(
            "Definition has no recognized Environment parts",
            Assert.Throws<EnvironmentDefinitionException>(() => EnvironmentDefinition.UnpackDefinition(definition, "unused")).Message);
        Assert.Equal(
            "Definition response has no parts",
            Assert.Throws<EnvironmentDefinitionException>(() => EnvironmentDefinition.DefinitionToDiffText(new JsonObject())).Message);
    }

    [Fact]
    public void DiffTextMatchesPython()
    {
        foreach (var node in Golden.Load("environment/diff_cases.json")["texts"]!.AsArray())
        {
            Assert.Equal(node!["text"]!.GetValue<string>(), EnvironmentDefinition.PartsToDiffText(node["parts"]!.AsArray()));
        }
    }

    // --- ops (tests/test_environment_ops.py) ---

    [Fact]
    public void DownloadWritesFolder()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = EnvironmentOps.Download(fake.Client, new WorkItem(new Target(WS, Env), tmp.Combine("SparkDev")));
        Assert.True(result.Ok, result.Message);
        Assert.Equal("runtime: 1.3\n", File.ReadAllText(tmp.Combine("SparkDev.Environment/Setting/Sparkcompute.yml")));
    }

    [Fact]
    public void CreateUsesEnvironmentTypeAndFolderName()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var result = EnvironmentOps.Deploy(fake.Client, new WorkItem(new Target(WS), WriteFolder(tmp, "SparkDev.Environment")));
        Assert.True(result.Ok, result.Message);
        Assert.Equal("SparkDev", fake.LastCreate!["displayName"]!.GetValue<string>());
        Assert.Equal("Environment", fake.LastCreate["type"]!.GetValue<string>());
        Assert.StartsWith("created SparkDev (9999999) from ", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OverwritePlatformControlsUpdateMetadata()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        Assert.True(EnvironmentOps.Deploy(fake.Client, new WorkItem(new Target(WS, Env), WriteFolder(tmp, "A.Environment", withPlatform: true))).Ok);
        Assert.Equal("?updateMetadata=true", fake.LastUpdate!.Uri.Query);
        Assert.True(EnvironmentOps.Deploy(fake.Client, new WorkItem(new Target(WS, Env), WriteFolder(tmp, "B.Environment"))).Ok);
        Assert.Equal(string.Empty, fake.LastUpdate!.Uri.Query);
    }

    [Fact]
    public void DeleteUsesEnvironmentsEndpoint()
    {
        var fake = new Fake();
        Assert.True(EnvironmentOps.RunDeleteBatch(fake.Client, [new WorkItem(new Target(WS, Env), null)])[0].Ok);
        Assert.Single(fake.Http.Requests, r => r.Method == HttpMethod.Delete && r.Path.EndsWith($"/{WS}/environments/{Env}", StringComparison.Ordinal));
    }

    // --- compare (tests/test_environment_compare.py) ---

    [Fact]
    public void CompareIgnoresPlatformAndReportsDiff()
    {
        using var tmp = new TempDir();
        var fake = new Fake { Remote = Definition(withPlatform: true) };
        var same = EnvironmentOps.Compare(fake.Client, new WorkItem(new Target(WS, Env), WriteFolder(tmp, "Same.Environment", withPlatform: true)));
        Assert.True(same.Ok && same.Identical, same.Error);

        var diff = EnvironmentOps.Compare(fake.Client, new WorkItem(new Target(WS, Env), WriteFolder(tmp, "Other.Environment", runtime: "1.2")));
        Assert.True(diff.Ok && !diff.Identical);
        Assert.Contains("-runtime: 1.3\n+runtime: 1.2\n", diff.DiffText, StringComparison.Ordinal);
    }

    // --- dry-run and confirm ---

    [Fact]
    public void DryRunLocalAndRemote()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "SparkDev.Environment");
        using var scope = new ConsoleScope();
        var code = EnvironmentSync.RunEnvironmentCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [$"{WS}:{Env}"], OriginValues = [folder], DryRun = true, GetEnv = _ => null },
            () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("(Environment folder)", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target environment 'SparkDev' (2222222) [deploy]", output, StringComparison.Ordinal);
        Assert.Null(fake.LastUpdate);
    }

    [Fact]
    public void ConfirmOverwriteNamesEnvironment()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var folder = WriteFolder(tmp, "SparkDev.Environment");
        using var scope = new ConsoleScope("n\n");
        var code = EnvironmentSync.RunEnvironmentCommand(
            new SyncRequest { Mode = CommandMode.Deploy, TargetValues = [$"{WS}:{Env}"], OriginValues = [folder], GetEnv = _ => null },
            () => fake.Client);
        var output = Ui.Echo.StripAnsi(scope.Out.Output).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.User, code);
        Assert.Contains(
            $"About to overwrite remote Environment(s):\n  - SparkDev (2222222, type=Environment) in Dev (1111111) with `{Display.DisplayFormat.FormatLocalPath(folder)}`\nAre you sure? [y/N]: ",
            output,
            StringComparison.Ordinal);
        Assert.Null(fake.LastUpdate);
    }
}
