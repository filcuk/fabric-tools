using FabricTools.Cli;
using FabricTools.Cli.Commands;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Platform;
using FabricTools.Ui;

namespace FabricTools.Tests;

/// <summary><c>manifest</c> and <c>env</c> commands (ports the CLI tests of test_manifest.py), help and usage errors.</summary>
[Collection(SerialConsoleTests.Name)]
public sealed class LocalCommandTests : IDisposable
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Item = "22222222-2222-2222-2222-222222222222";
    private const string Item2 = "33333333-3333-3333-3333-333333333333";

    private static readonly string[] HelpOrder = ["Local", "manifest", "env ", "pack ", "Fabric ", "inspect", "dataflow-gen1"];

    private readonly string _cwd = Directory.GetCurrentDirectory();
    private readonly TempDir _tmp = new();

    public LocalCommandTests() => Directory.SetCurrentDirectory(_tmp.Path);

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_cwd);
        EnvCommand.Store = null;
        _tmp.Dispose();
    }

    private string Save(string name, params string[] items)
    {
        var notebook = _tmp.Write("etl.ipynb", "{}");
        var work = (items.Length == 0 ? [Item] : items).Select(i => new WorkItem(new Target(WS, i), notebook)).ToList();
        return Manifest.Save(_tmp.Combine(name), Manifest.FromWorkItems(work)).Path;
    }

    private static (int Code, string Text) Invoke(string? input, params string[] args)
    {
        using var scope = new ConsoleScope(input);
        using var output = new StringWriter();
        var code = CliApp.Invoke(args, output, output, _ => null);
        return (code, Echo.StripAnsi(output + scope.Out.Output + scope.Err.Output));
    }

    [Fact]
    public void InspectFolderSummariesAndBrokenFile()
    {
        Save("alpha");
        Save("beta", Item, Item2);
        _tmp.Write("broken.ftdep", "{not-json");
        var (code, text) = Invoke(null, "manifest", "inspect");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("alpha.ftdep  kind=pack[notebook]  schemaVersion=3  entries=1", text, StringComparison.Ordinal);
        Assert.Contains("beta.ftdep  kind=pack[notebook]  schemaVersion=3  entries=2", text, StringComparison.Ordinal);
        Assert.Contains("broken.ftdep  error:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void InspectOneManifestOrFolder()
    {
        Save("cwd_only");
        Directory.CreateDirectory("jobs");
        var one = Invoke(null, "manifest", "inspect", "-m", "cwd_only");
        Assert.Contains("kind: pack", one.Text, StringComparison.Ordinal);
        Assert.Contains("entries: 1", one.Text, StringComparison.Ordinal);
        var empty = Invoke(null, "manifest", "inspect", "-m", "jobs");
        Assert.Equal(ExitCodes.Ok, empty.Code);
        Assert.Contains("No .ftdep manifests in", empty.Text, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.User, Invoke(null, "manifest", "inspect", "-m", "missing").Code);
    }

    [Fact]
    public void ListShowsFilenamesOnly()
    {
        Assert.Contains("No .ftdep manifests in the current folder.", Invoke(null, "manifest", "list").Text, StringComparison.Ordinal);
        Save("alpha");
        _tmp.Write("broken.ftdep", "{not-json");
        Assert.Equal(["alpha.ftdep", "broken.ftdep"], Invoke(null, "manifest", "list").Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public void DeleteConfirmsAndRefusesFilter()
    {
        var path = Save("demo");
        Assert.Equal(ExitCodes.User, Invoke("n\n", "manifest", "delete", "-m", "demo").Code);
        var filtered = Invoke(null, "manifest", "delete", "-s", "-m", "demo", "-f", "x");
        Assert.Equal(ExitCodes.User, filtered.Code);
        Assert.Contains("--filter", filtered.Text, StringComparison.Ordinal);
        Assert.True(File.Exists(path));

        var (code, text) = Invoke(null, "manifest", "delete", "-s", "-m", "demo");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Deleted local manifest file", text, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
        Assert.Contains("manifest not found", Invoke(null, "manifest", "delete", "-s", "-m", "demo").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void MoveKeepsRelativePathsWorking()
    {
        var source = Save("demo");
        Assert.Equal(ExitCodes.User, Invoke("n\n", "manifest", "move", "-m", "demo", "other").Code);
        Assert.True(File.Exists(source));

        var (code, text) = Invoke(null, "manifest", "move", "-s", "-m", "demo", "subdir/renamed");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Moved local manifest file", text, StringComparison.Ordinal);
        Assert.False(File.Exists(source));
        var moved = _tmp.Combine("subdir", "renamed.ftdep");
        Assert.Contains("\"../etl.ipynb\"", File.ReadAllText(moved), StringComparison.Ordinal);
        Assert.True(File.Exists(Manifest.WorkItemsFrom(Manifest.Load(moved), ManifestKinds.Notebook).Items[0].File));
    }

    [Fact]
    public void MoveOverwritesAndMovesUnreadableFilesAsTheyAre()
    {
        var source = Save("alpha");
        var original = File.ReadAllText(source);
        var dest = Save("beta", Item2);
        Assert.Equal(ExitCodes.Ok, Invoke(null, "manifest", "move", "-s", "-m", "alpha", "beta").Code);
        Assert.False(File.Exists(source));
        Assert.Equal(original, File.ReadAllText(dest));

        _tmp.Write("broken.ftdep", "{not-json");
        Assert.Equal(ExitCodes.Ok, Invoke(null, "manifest", "move", "-s", "-m", "broken", "sub/broken").Code);
        Assert.Equal("{not-json", File.ReadAllText(_tmp.Combine("sub", "broken.ftdep")));
        Assert.Contains("manifest not found", Invoke(null, "manifest", "move", "-s", "-m", "missing", "dest").Text, StringComparison.Ordinal);
    }

    private sealed class FakeStore : IUserEnvironmentStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public void Write(string name, string value) => Values[name] = value;

        public void Delete(string name) => Values.Remove(name);
    }

    [Fact]
    public void EnvSetAndUnsetUseTheStoreAndHideSecrets()
    {
        var store = new FakeStore();
        EnvCommand.Store = store;
        const string Name = "AZURE_CLIENT_SECRET";
        var before = Environment.GetEnvironmentVariable(Name);
        try
        {
            var (code, text) = Invoke(null, "env", "set", Name, "hunter2");
            Assert.Equal(ExitCodes.Ok, code);
            Assert.Equal("hunter2", store.Values[Name]);
            Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
            Assert.Equal(ExitCodes.Ok, Invoke(null, "env", "unset", Name).Code);
            Assert.Empty(store.Values);
            Assert.Equal(ExitCodes.User, Invoke(null, "env", "set", "PATH", "x").Code);
            Assert.Empty(store.Values);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Name, before);
        }
    }

    [Fact]
    public void EnvListShowsTheCatalog() =>
        Assert.Contains("FABRIC_TOOLS_READONLY", Invoke(null, "env", "list").Text, StringComparison.Ordinal);

    [Theory]
    [InlineData("Missing argument 'NAME'.", "env", "set")]
    [InlineData("Missing argument 'VALUE'.", "env", "set", "X")]
    [InlineData("No such option: --nope", "env", "set", "--nope", "x")]
    [InlineData("Missing argument 'DESTINATION'.", "manifest", "move")]
    [InlineData("Missing option --manifest / -m.", "pack", "deploy")]
    [InlineData("Missing option --target / -t.", "inspect", "item", "list")]
    public void UsageErrors(string message, params string[] args)
    {
        EnvCommand.Store = new FakeStore();
        var (code, text) = Invoke(null, args);
        Assert.Equal(CliApp.UsageErrorCode, code);
        Assert.Contains(message, text, StringComparison.Ordinal);
    }

    [Fact]
    public void ValuesAfterDoubleDashAreLiteral()
    {
        var store = new FakeStore();
        EnvCommand.Store = store;
        const string Name = "FABRIC_TOOLS_GUID_LENGTH";
        var before = Environment.GetEnvironmentVariable(Name);
        try
        {
            Assert.Equal(ExitCodes.Ok, Invoke(null, "env", "set", "--", Name, "-1").Code);
            Assert.Equal("-1", store.Values[Name]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Name, before);
        }
    }

    [Fact]
    public void HelpShowsPanelsArgumentsAndShortHelp()
    {
        var root = Invoke(null, "--help").Text;
        var at = 0;
        foreach (var word in HelpOrder)
        {
            var next = root.IndexOf(word, at, StringComparison.Ordinal);
            Assert.True(next >= at, $"{word} out of order");
            at = next;
        }

        var set = Invoke(null, "env", "set", "--help").Text;
        Assert.Contains("Usage: fabric-tools env set [OPTIONS] NAME VALUE", set, StringComparison.Ordinal);
        Assert.Contains("Arguments", set, StringComparison.Ordinal);
        Assert.Contains("<NAME> <VALUE>", Invoke(null, "env", "--help").Text, StringComparison.Ordinal);
        Assert.DoesNotContain("--silent", Invoke(null, "pack", "compare", "--help").Text, StringComparison.Ordinal);
        Assert.DoesNotContain("--remap", Invoke(null, "pack", "delete", "--help").Text, StringComparison.Ordinal);
    }
}
