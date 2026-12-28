using System.Text.Json.Nodes;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Tests;

/// <summary>Ports of <c>tests/test_parsing.py</c> and <c>tests/test_remote_expand.py</c>.</summary>
public class ParsingTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string A = "22222222-2222-2222-2222-222222222222";
    private const string B = "33333333-3333-3333-3333-333333333333";
    private const string WS2 = "44444444-4444-4444-4444-444444444444";

    [Fact]
    public void ParseTargets_CommaAndCreate()
    {
        var targets = EndpointParser.ParseTargetValues([$"{WS}:{A},{WS}:{B}", WS2]);
        Assert.Equal(3, targets.Count);
        Assert.Equal(A, targets[0].ItemId);
        Assert.True(targets[2].IsCreate);
    }

    [Fact]
    public void ParseTargets_ShorthandInheritsWorkspace()
    {
        var targets = EndpointParser.ParseTargetValues([$"{WS}:{A},{B}"]);
        Assert.Equal([new Target(WS, A), new Target(WS, B)], targets);
    }

    [Fact]
    public void ParseTargets_SeparateFlagsPerWorkspace()
    {
        var targets = EndpointParser.ParseTargetValues([$"{WS}:{A},{B}", $"{WS2}:{A},{B}"]);
        Assert.Equal([WS, WS, WS2, WS2], targets.Select(t => t.WorkspaceId));
        Assert.Equal([A, B, A, B], targets.Select(t => t.ItemId));
    }

    [Theory]
    [InlineData($"{WS}:{A},{WS2}:{B}")]
    [InlineData($"{WS}:{A},{B},{WS2}:{A}")]
    public void ParseTargets_RejectsMultiWorkspaceOverwriteInOneFlag(string value)
    {
        var exc = Assert.Throws<ParseException>(() => EndpointParser.ParseTargetValues([value]));
        Assert.Contains("one workspace", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseTargets_AllowsMultiWorkspaceCreateCsv()
    {
        Assert.Equal([new Target(WS), new Target(WS2)], EndpointParser.ParseTargetValues([$"{WS},{WS2}"]));
    }

    [Fact]
    public void ParseTargets_AllowsSpacesAfterCommas()
    {
        Assert.Equal([A, B], EndpointParser.ParseTargetValues([$"{WS}:{A}, {WS}:{B}"]).Select(t => t.ItemId));
    }

    [Fact]
    public void ParseTargets_NormalizesPythonUuidForms()
    {
        var targets = EndpointParser.ParseTargetValues(["{" + WS.ToUpperInvariant() + "}:" + A.Replace("-", "", StringComparison.Ordinal)]);
        Assert.Equal(new Target(WS, A), targets[0]);
    }

    [Fact]
    public void ParseOrigin_ShorthandAndErrors()
    {
        Assert.Equal([new Target(WS, A), new Target(WS, B)], EndpointParser.ParseOriginValues([$"{WS}:{A},{B}"]));
        Assert.Contains("one workspace", Assert.Throws<ParseException>(() => EndpointParser.ParseOriginValues([$"{WS}:{A},{WS2}:{B}"])).Message, StringComparison.Ordinal);
        Assert.Contains("workspace:artifact", Assert.Throws<ParseException>(() => EndpointParser.ParseOriginValues([WS])).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("11111111-1111-1111-1111-11111111111g")]
    public void ParseTargets_NonGuidIsLocalPath(string value)
    {
        var exc = Assert.Throws<ParseException>(() => EndpointParser.ParseTargetValues([value]));
        Assert.Contains("local path", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejoin_SpacedCsvTargets()
    {
        string[] argv = ["notebook", "compare", "-t", $"{WS}:{A},", $"{WS}:{B},", $"{WS}:{A}", "-o", "notebook.ipynb", "-m", "power2-dlm"];
        var joined = EndpointParser.RejoinSpacedCsvArgv(argv);
        Assert.Equal(["notebook", "compare", "-t", $"{WS}:{A}, {WS}:{B}, {WS}:{A}", "-o", "notebook.ipynb", "-m", "power2-dlm"], joined);
        Assert.Equal(3, EndpointParser.ParseTargetValues([joined[3]]).Count);
    }

    [Fact]
    public void Rejoin_LeavesNonCsvAlone()
    {
        string[] argv = ["notebook", "download", "-o", $"{WS}:{A}", "-t", "a.ipynb"];
        Assert.Equal(argv, EndpointParser.RejoinSpacedCsvArgv(argv));
    }

    [Fact]
    public void Rejoin_Cells()
    {
        Assert.Equal(
            ["notebook", "deploy", "-c", "1, 3, 5", "-t", WS],
            EndpointParser.RejoinSpacedCsvArgv(["notebook", "deploy", "-c", "1,", "3,", "5", "-t", WS]));
    }

    [Fact]
    public void Download_OriginRemoteOptionalTargetPath()
    {
        var items = EndpointParser.BuildWorkItemsFromCli(CommandMode.Download, [$"{WS}:{A},{WS}:{B}"], ["one.ipynb"], dryRun: false);
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal("one.ipynb", i.File));
        Assert.Equal(A, items[0].Target!.ItemId);
    }

    [Theory]
    [InlineData(".", ".\\")]
    [InlineData(".\\", ".\\")]
    [InlineData("./", ".\\")]
    [InlineData("..", "..\\")]
    [InlineData("out\\..", "out\\..\\")]
    [InlineData("C:\\", "C:\\")]
    [InlineData(".\\out\\", "out\\")]
    [InlineData("out/", "out\\")]
    public void Download_TargetFolder_IsMarked(string path, string expected)
    {
        var items = EndpointParser.BuildWorkItemsFromCli(CommandMode.Download, [$"{WS}:{A}"], [path], dryRun: false);
        Assert.Equal(expected, items[0].File);
    }

    [Fact]
    public void Download_TargetBareDrive_FailsBeforeAuth()
    {
        var exc = Assert.Throws<ParseException>(() =>
            EndpointParser.BuildWorkItemsFromCli(CommandMode.Download, [$"{WS}:{A}"], ["C:"], dryRun: false));
        Assert.Contains("must name the artifact or a folder", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CompareAndDeploy_DropTrailingSeparator()
    {
        foreach (var mode in new[] { CommandMode.Compare, CommandMode.Deploy })
        {
            var items = EndpointParser.BuildWorkItemsFromCli(mode, [$"{WS}:{A}"], ["etl.Notebook\\"], dryRun: false);
            Assert.Equal("etl.Notebook", items[0].File);
        }
    }

    [Fact]
    public void ResolveDownloadFiles_UsesRemoteNamePerFolder()
    {
        var remote = new Target(WS, A);
        string?[] files = [null, "a\\", "a\\", "b\\", "..\\", "named", "x.ipynb\\"];
        var items = LocalPaths.ResolveDownloadFiles(
            [.. files.Select(f => new WorkItem(remote, f))],
            ".ipynb",
            path => LocalPaths.EnsureKindPathSuffix(path, ".ipynb"),
            _ => "NB");
        Assert.Equal(
            ["NB.ipynb", "a\\NB.ipynb", "a\\NB (2).ipynb", "b\\NB.ipynb", "..\\NB.ipynb", "named.ipynb", "x.ipynb"],
            items.Select(i => i.File));
    }

    [Theory]
    [InlineData("..\\ETL")]
    [InlineData("out\\ETL.ipynb")]
    public void Download_TargetInOtherFolder_IsAccepted(string path)
    {
        var items = EndpointParser.BuildWorkItemsFromCli(CommandMode.Download, [$"{WS}:{A}"], [path], dryRun: false);
        Assert.Equal(path, items[0].File);
    }

    [Fact]
    public void CompareAndDeploy_AcceptDownloadShapedFlags()
    {
        foreach (var mode in new[] { CommandMode.Compare, CommandMode.Deploy })
        {
            var items = EndpointParser.BuildWorkItemsFromCli(mode, [$"{WS}:{A}"], ["one.ipynb"], dryRun: false);
            Assert.Equal([new WorkItem(new Target(WS, A), "one.ipynb")], items);
        }
    }

    [Theory]
    [InlineData($"{WS}/dataflows/{A}")]
    [InlineData($"/{WS}/dataflows/{A}")]
    [InlineData($"groups/{WS}/reports/{A}/ReportSection1")]
    [InlineData($"https://app.fabric.microsoft.com/groups/{WS}/synapsenotebooks/{A}?experience=fabric-developer")]
    [InlineData($"https://app.powerbi.com/groups/{WS}/reports/{A}/ReportSection?ctid=x#frag")]
    [InlineData($"https://api.fabric.microsoft.com/v1/workspaces/{WS}/notebooks/{A}")]
    [InlineData($"https://api.powerbi.com/v1.0/myorg/groups/{WS}/datasets/{A}/refreshes")]
    [InlineData($"HTTPS://APP.FABRIC.MICROSOFT.COM/GROUPS/{WS}/NOTEBOOKS/{A}")]
    public void ParseTargets_LinkSelectors(string value)
    {
        Assert.Equal([new Target(WS, A)], EndpointParser.ParseTargetValues([value]));
        Assert.Equal([new Target(WS, A)], EndpointParser.ParseOriginValues([value]));
    }

    [Fact]
    public void ParseTargets_LinkNormalizesUppercaseGuids()
    {
        var value = $"{WS.ToUpperInvariant()}/dataflows/{A.ToUpperInvariant()}";
        Assert.Equal([new Target(WS, A)], EndpointParser.ParseTargetValues([value]));
    }

    [Fact]
    public void ParseTargets_LinkThenBareGuidInheritsWorkspace()
    {
        Assert.Equal(
            [new Target(WS, A), new Target(WS, B)],
            EndpointParser.ParseTargetValues([$"https://app.powerbi.com/groups/{WS}/reports/{A}, {B}"]));
    }

    [Theory]
    [InlineData($"{WS}/")]
    [InlineData($"groups/{WS}/list")]
    [InlineData($"https://app.fabric.microsoft.com/groups/{WS}/list?experience=fabric-developer")]
    public void ParseTargets_WorkspaceLinkIsCreateTarget(string value)
    {
        Assert.Equal([new Target(WS)], EndpointParser.ParseTargetValues([value]));
        var exc = Assert.Throws<ParseException>(() => EndpointParser.ParseOriginValues([value]));
        Assert.Contains("missing artifact id", exc.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData($"https://app.fabric.microsoft.com/groups/me/synapsenotebooks/{A}", "My workspace")]
    [InlineData("https://app.fabric.microsoft.com/home", "invalid --target remote selector")]
    public void ParseTargets_UnparsedWebUrlIsError(string value, string expected)
    {
        var exc = Assert.Throws<ParseException>(() => EndpointParser.ParseTargetValues([value]));
        Assert.Contains(expected, exc.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData($"{WS}/one.ipynb")]
    [InlineData($"exports/{WS}/notebooks/{A}")]
    [InlineData($"{WS}/notebooks/{A}/ETL.ipynb")]
    [InlineData($"v1/{WS}/notebooks/{A}")]
    public void ParseTargets_LocalPathsWithGuidFoldersStayPaths(string value)
    {
        var classified = EndpointParser.ClassifyCliEndpoints(null, [value], CommandMode.Download);
        Assert.Empty(classified.TargetRemotes);
        Assert.Single(classified.TargetPaths);
    }

    [Fact]
    public void DeployCreate_RemoteOnOriginLocalOnTarget()
    {
        var items = EndpointParser.BuildWorkItemsFromCli(CommandMode.Deploy, [WS], ["one.ipynb"], dryRun: false);
        Assert.Equal([new WorkItem(new Target(WS), "one.ipynb")], items);
    }

    [Fact]
    public void Path_NotTreatedAsGuid_AndNormalizedLikePathlib()
    {
        var items = EndpointParser.BuildWorkItemsFromCli(CommandMode.Deploy, ["./my-notebook.ipynb"], [WS], dryRun: false);
        Assert.Equal("my-notebook.ipynb", items[0].File);
        Assert.True(items[0].Target!.IsCreate);
    }

    [Fact]
    public void DeployOrigin_Broadcast()
    {
        var items = EndpointParser.BuildWorkItemsFromCli(CommandMode.Deploy, [$"{WS}:{A}"], [$"{WS}:{A}", $"{WS2}:{B}"], dryRun: false);
        Assert.Equal(items[0].Origin, items[1].Origin);
        Assert.Null(items[0].File);
        Assert.Equal([WS, WS2], items.Select(i => i.Target!.WorkspaceId));
    }

    [Fact]
    public void Delete_TargetsOnly_AndDryRun()
    {
        var items = EndpointParser.BuildWorkItemsFromCli(CommandMode.Delete, null, [$"{WS}:{A}", $"{WS2}:{B}"], dryRun: false);
        Assert.Equal(2, items.Count);
        Assert.Null(items[0].File);
        Assert.Single(EndpointParser.BuildWorkItemsFromCli(CommandMode.Delete, null, [$"{WS}:{A}"], dryRun: true));
    }

    [Fact]
    public void InternalBuildWorkItems_StillPairs()
    {
        var targets = EndpointParser.ParseTargetValues([$"{WS}:{A},{WS}:{B}"]);
        var files = EndpointParser.ParseFileValues(["one.ipynb"]);
        var items = EndpointParser.BuildWorkItems(CommandMode.Download, targets, files);
        Assert.Equal(2, items.Count);
        Assert.Equal("one.ipynb", items[0].File);
    }

    [Fact]
    public void Wildcard_ParsesOnTargetAndOrigin()
    {
        var target = Assert.Single(EndpointParser.ParseTargetValues([$"{WS}:*"]));
        Assert.True(target.Wildcard);
        Assert.Null(target.ItemId);
        Assert.False(target.IsCreate);
        Assert.Equal($"{WS}:*", target.Label());
        Assert.True(EndpointParser.ParseOriginValues([$"{WS}:*"])[0].Wildcard);

        var mixed = EndpointParser.ParseTargetValues([$"{WS}:*,{WS}:{A}"]);
        Assert.True(mixed[0].Wildcard);
        Assert.Equal(A, mixed[1].ItemId);
    }

    [Fact]
    public void Filter_RequiresWildcard()
    {
        var exc = Assert.Throws<ParseException>(() => RemoteExpand.ValidateFilterUsage("etl", hasWildcard: false));
        Assert.Contains("only valid with workspaceId:*", exc.Message, StringComparison.Ordinal);
        RemoteExpand.ValidateFilterUsage("etl", hasWildcard: true);
        RemoteExpand.ValidateFilterUsage("", hasWildcard: false);
    }

    [Fact]
    public void Expand_ClassifiedThenBuild()
    {
        var classified = EndpointParser.ClassifyCliEndpoints([$"{WS}:*"], null, CommandMode.Download);
        Assert.True(RemoteExpand.ClassifiedHasWildcard(classified));
        var expanded = RemoteExpand.ExpandClassified(
            classified, _ => [new JsonObject { ["id"] = A, ["displayName"] = "N" }], null, "Notebook");
        var item = Assert.Single(EndpointParser.BuildWorkItemsFromClassified(CommandMode.Download, expanded, dryRun: false));
        Assert.Equal(A, item.Target!.ItemId);
    }

    [Fact]
    public void Expand_ListFailureBecomesExpandError()
    {
        var exc = Assert.Throws<ExpandException>(() => RemoteExpand.ExpandTargets(
            [new Target(WS, Wildcard: true)], _ => throw new InvalidOperationException("boom"), null, "Notebook"));
        Assert.StartsWith("failed to list Notebook items in workspace ", exc.Message, StringComparison.Ordinal);
        Assert.EndsWith(": boom", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Expand_RowWithoutId()
    {
        var exc = Assert.Throws<ExpandException>(() => RemoteExpand.ExpandTargets(
            [new Target(WS, Wildcard: true)], _ => [new JsonObject { ["displayName"] = "x" }], null, "Notebook"));
        Assert.Contains("returned an item without id", exc.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Sales ETL", ".ipynb", "Sales ETL.ipynb")]
    [InlineData("a/b", "json", "a_b.json")]
    public void DefaultDownloadPaths_SanitizeAndExtension(string name, string ext, string expected)
    {
        Assert.Equal([expected], LocalPaths.DefaultDownloadPaths([name], ext));
    }

    [Fact]
    public void EnsureKindPathSuffix_KeepsContentfulBareFolder()
    {
        Assert.Equal("ETL", LocalPaths.EnsureKindPathSuffix("ETL", ".Notebook", bareContentOk: _ => true));
        Assert.Equal("ETL.Notebook", LocalPaths.EnsureKindPathSuffix("ETL", ".Notebook", bareContentOk: _ => false));
    }
}
