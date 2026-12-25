using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Tests;

/// <summary>Multi-kind pack orchestration.</summary>
[Collection(SerialConsoleTests.Name)]
public sealed class PackTests : IDisposable
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string A = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string B = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string New = "cccccccc-cccc-cccc-cccc-cccccccccccc";
    private const string Old = "dddddddd-dddd-dddd-dddd-dddddddddddd";
    private const string Mapped = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee";

    private readonly TempDir _tmp = new();
    private readonly MockHttp _http;
    private string? _failPath;

    public PackTests() => _http = new MockHttp(request =>
    {
        if (_failPath is not null && request.Method != HttpMethod.Get && request.Path.Contains(_failPath, StringComparison.Ordinal))
        {
            return MockHttp.Respond(400, new JsonObject { ["message"] = "refused" });
        }

        if (request.Path.EndsWith("/getDefinition", StringComparison.Ordinal))
        {
            var library = request.Path.Contains("variableLibraries", StringComparison.Ordinal);
            return MockHttp.Respond(200, Definition(library
                ? [("variables.json", """{"variables": ["remote"]}"""), ("settings.json", "{}")]
                : [("pipeline-content.json", """{"properties": {"activities": ["remote"]}}""")]));
        }

        if (request.Method == HttpMethod.Get)
        {
            return MockHttp.Respond(200, new JsonObject { ["id"] = A, ["displayName"] = "Thing" });
        }

        return request.Method == HttpMethod.Delete
            ? MockHttp.Respond(200)
            : MockHttp.Respond(200, new JsonObject { ["id"] = New, ["displayName"] = "Thing" });
    });

    public void Dispose() => _tmp.Dispose();

    private static JsonObject Definition((string Path, string Text)[] parts) => new()
    {
        ["definition"] = new JsonObject
        {
            ["parts"] = new JsonArray([.. parts.Select(p => new JsonObject
            {
                ["path"] = p.Path,
                ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(p.Text)),
                ["payloadType"] = "InlineBase64",
            })]),
        },
    };

    /// <summary>Pack listing the pipeline first, so ordering has something to change.</summary>
    private string Pack(string? pipelineId = A, string? libraryId = B)
    {
        _tmp.Write("ETL, daily.DataPipeline/pipeline-content.json", $$"""{"properties": {"ref": "{{Old}}"} }""");
        _tmp.Write("Vars.VariableLibrary/variables.json", """{"variables": []}""");
        _tmp.Write("Vars.VariableLibrary/settings.json", "{}");
        var pipeline = Manifest.FromWorkItems(
            [new WorkItem(new Target(WS, pipelineId), _tmp.Combine("ETL, daily.DataPipeline"))], kind: ManifestKinds.Pipeline);
        var library = Manifest.FromWorkItems(
            [new WorkItem(new Target(WS, libraryId), _tmp.Combine("Vars.VariableLibrary"))], kind: ManifestKinds.VariableLibrary);
        return Manifest.Save(_tmp.Combine("all"), pipeline with { Entries = [.. pipeline.Entries, .. library.Entries] }).Path;
    }

    private int Run(CommandMode mode, string pack, bool dryRun = false, bool silent = true, bool readOnly = false, string? remap = null) =>
        PackRunner.RunPackCommand(
            new PackRequest
            {
                Mode = mode,
                Manifest = pack,
                Silent = silent,
                DryRun = dryRun,
                RemapValues = remap is null ? null : [remap],
                GetEnv = name => readOnly && name == ReadOnlyGuard.ReadOnlyEnv ? "1" : null,
            },
            _http.Fabric,
            _http.PowerBi);

    private List<string> Writes() =>
        [.. _http.Requests.Where(r => r.Method != HttpMethod.Get && !r.Path.EndsWith("/getDefinition", StringComparison.Ordinal)).Select(r => r.Path)];

    [Fact]
    public void DeployOrdersKindsAndDeleteReversesThem()
    {
        using var scope = new ConsoleScope();
        var pack = Pack();
        Assert.Equal(ExitCodes.Ok, Run(CommandMode.Deploy, pack));
        var output = scope.Out.Output;
        Assert.True(
            output.IndexOf("pack deploy: variable-library (1 entry)", StringComparison.Ordinal)
            < output.IndexOf("pack deploy: pipeline (1 entry)", StringComparison.Ordinal));
        Assert.Contains("variableLibraries", Writes()[0], StringComparison.Ordinal);

        _http.Requests.Clear();
        Assert.Equal(ExitCodes.Ok, Run(CommandMode.Delete, pack));
        Assert.Contains(A, Writes()[0], StringComparison.Ordinal);
        Assert.Contains(B, Writes()[1], StringComparison.Ordinal);
    }

    [Fact]
    public void CreatedIdsAreSavedEvenWhenALaterKindFails()
    {
        using var scope = new ConsoleScope();
        var pack = Pack(libraryId: null);
        _failPath = "dataPipelines";
        Assert.Equal(ExitCodes.User, Run(CommandMode.Deploy, pack));
        Assert.Contains("Wrote manifest:", scope.Out.Output, StringComparison.Ordinal);
        var saved = Manifest.Load(pack);
        Assert.Equal([ManifestKinds.Pipeline, ManifestKinds.VariableLibrary], saved.Entries.Select(e => e.Kind));
        Assert.Equal([A, New], saved.Entries.Select(e => e.ItemId));
    }

    [Fact]
    public void DeployStopsAtTheFirstFailingKind()
    {
        using var scope = new ConsoleScope();
        _failPath = "variableLibraries";
        Assert.Equal(ExitCodes.User, Run(CommandMode.Deploy, Pack()));
        Assert.DoesNotContain("pack deploy: pipeline", scope.Out.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void CompareReportsEveryKind()
    {
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.User, Run(CommandMode.Compare, Pack()));
        Assert.Contains("pack compare: variable-library", scope.Out.Output, StringComparison.Ordinal);
        Assert.Contains("pack compare: pipeline", scope.Out.Output, StringComparison.Ordinal);
        Assert.Empty(Writes());
    }

    [Fact]
    public void DeleteChecksTheWholePackFirst()
    {
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.User, Run(CommandMode.Delete, Pack(libraryId: null)));
        Assert.Contains("entries[1]", scope.Err.Output, StringComparison.Ordinal);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public void RemapAppliesToRemappableEntriesOnly()
    {
        using var scope = new ConsoleScope();
        var map = _tmp.Write("map.json", $$"""{"{{Old}}": "{{Mapped}}"}""");
        Assert.Equal(ExitCodes.Ok, Run(CommandMode.Deploy, Pack(), remap: map));
        var update = _http.Requests.Last(r => r.Path.Contains("dataPipelines", StringComparison.Ordinal) && r.Path.EndsWith("/updateDefinition", StringComparison.Ordinal));
        var part = update.Json!["definition"]!["parts"]!.AsArray().Single(p => p!["path"]!.GetValue<string>() == "pipeline-content.json");
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(part!["payload"]!.GetValue<string>()));
        Assert.Contains(Mapped, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Old, text, StringComparison.Ordinal);
    }

    [Fact]
    public void RemapWithoutRemappableEntriesFails()
    {
        using var scope = new ConsoleScope();
        var map = _tmp.Write("map.json", $$"""{"{{Old}}": "{{Mapped}}"}""");
        Pack();
        var library = Manifest.FromWorkItems(
            [new WorkItem(new Target(WS, B), _tmp.Combine("Vars.VariableLibrary"))], kind: ManifestKinds.VariableLibrary);
        var (path, _) = Manifest.Save(_tmp.Combine("lib"), library);
        Assert.Equal(ExitCodes.User, Run(CommandMode.Deploy, path, remap: map));
        Assert.Contains("no remappable entries", scope.Err.Output, StringComparison.Ordinal);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public void DryRunAndReadOnlyChangeNothing()
    {
        using var scope = new ConsoleScope();
        var pack = Pack(libraryId: null);
        var before = File.ReadAllText(pack);
        Assert.Equal(ExitCodes.Ok, Run(CommandMode.Deploy, pack, dryRun: true));
        Assert.Contains("pack deploy: pipeline", scope.Out.Output, StringComparison.Ordinal);
        Assert.NotEqual(ExitCodes.Ok, Run(CommandMode.Deploy, pack, readOnly: true));
        Assert.Empty(Writes());
        Assert.Equal(before, File.ReadAllText(pack));
    }

    [Fact]
    public void DownloadDryRunAcceptsMissingFolders()
    {
        var pack = Pack();
        Directory.Delete(_tmp.Combine("Vars.VariableLibrary"), recursive: true);
        using (var scope = new ConsoleScope())
        {
            Assert.Equal(ExitCodes.Ok, Run(CommandMode.Download, pack, dryRun: true));
            Assert.Contains("(will be created)", scope.Out.Output, StringComparison.Ordinal);
            Assert.Contains("(will be overwritten)", scope.Out.Output, StringComparison.Ordinal);
            Assert.False(Directory.Exists(_tmp.Combine("Vars.VariableLibrary")));
        }

        _tmp.Write("Vars.VariableLibrary", "a file in the way");
        using (var scope = new ConsoleScope())
        {
            Assert.Equal(ExitCodes.User, Run(CommandMode.Download, pack, dryRun: true));
            Assert.Contains("local fail", scope.Err.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DeclinedPromptStopsThePack()
    {
        using var scope = new ConsoleScope("n\n");
        Assert.Equal(ExitCodes.User, Run(CommandMode.Delete, Pack(), silent: false));
        Assert.Empty(Writes());
    }
}
