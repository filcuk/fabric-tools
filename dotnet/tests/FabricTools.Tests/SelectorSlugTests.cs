using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Tests;

/// <summary>Type segment of link selectors checked against the command kind.</summary>
[Collection(SerialConsoleTests.Name)]
public class SelectorSlugTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string A = "22222222-2222-2222-2222-222222222222";

    private static List<Target> Parse(string value, string kind, List<string>? warnings = null) =>
        [.. EndpointParser.ClassifyCliEndpoints(
            null, [value], CommandMode.Download, new SelectorKindCheck(kind, warnings is null ? null : warnings.Add)).TargetRemotes];

    [Theory]
    [InlineData("synapsenotebooks", ManifestKinds.Notebook)]
    [InlineData("Notebooks", ManifestKinds.Notebook)]
    [InlineData("dataflows", ManifestKinds.Dataflow)]
    [InlineData("dataflows", ManifestKinds.DataflowGen1)]
    [InlineData("dataflows-gen2", ManifestKinds.Dataflow)]
    [InlineData("reports", ManifestKinds.Report)]
    [InlineData("reports", ManifestKinds.PaginatedReport)]
    [InlineData("datasets", ManifestKinds.SemanticModel)]
    [InlineData("items", ManifestKinds.Pipeline)]
    public void MatchingSlugParses(string slug, string kind)
    {
        var warnings = new List<string>();
        Assert.Equal([new Target(WS, A)], Parse($"https://app.fabric.microsoft.com/groups/{WS}/{slug}/{A}", kind, warnings));
        Assert.Empty(warnings);
    }

    [Fact]
    public void KnownSlugOfOtherKindIsError()
    {
        var exc = Assert.Throws<ParseException>(() => Parse($"groups/{WS}/reports/{A}", ManifestKinds.Notebook));
        Assert.Contains("'reports' link", exc.Message, StringComparison.Ordinal);
        Assert.Contains("synapsenotebooks, notebooks or items", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownSlugWarnsAndParses()
    {
        var warnings = new List<string>();
        Assert.Equal([new Target(WS, A)], Parse($"{WS}/lakehouses/{A}", ManifestKinds.Notebook, warnings));
        Assert.Contains("'lakehouses'", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void NoCheckWithoutKind()
    {
        Assert.Equal([new Target(WS, A)], EndpointParser.ParseTargetValues([$"{WS}/reports/{A}"]));
    }

    [Fact]
    public void WorkspaceLinkSkipsCheck()
    {
        var targets = EndpointParser.ClassifyCliEndpoints(
            null, [$"groups/{WS}/list"], CommandMode.Deploy, new SelectorKindCheck(ManifestKinds.Notebook)).TargetRemotes;
        Assert.Equal([new Target(WS)], targets);
    }

    [Fact]
    public void PreSignInCheckPrintsWarningPanel()
    {
        using var console = new ConsoleScope();
        SyncCommon.CliNeedsWildcardExpand([$"{WS}/lakehouses/{A}"], null, CommandMode.Download, null, ManifestKinds.Notebook);
        Assert.Contains("Warning", console.Err.Output, StringComparison.Ordinal);
        Assert.Contains("lakehouses", console.Err.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveRejectsMismatchedLink()
    {
        Assert.Throws<ParseException>(() => SyncCommon.ResolveSyncInputs(
            CommandMode.Download, ManifestKinds.Notebook, null, [$"{WS}/reports/{A}"], false, null, null));
    }
}
