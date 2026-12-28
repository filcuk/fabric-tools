using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Kinds.Notebook;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Tests;

/// <summary>Behaviour pinned by <c>fixtures/</c>: outputs of the original Python CLI, now edited by hand when behaviour changes on purpose.</summary>
public class GoldenFixtureTests
{
    private static readonly Func<string, IEnumerable<JsonObject>> NoList = _ => [];

    [Fact]
    public void WorkItems_MatchPython()
    {
        var failures = new List<string>();
        foreach (var node in Golden.Load("parsing/cases.json")["workItems"]!.AsArray())
        {
            var c = node!.AsObject();
            var name = c["name"]!.GetValue<string>();
            var mode = Enum.Parse<CommandMode>(c["mode"]!.GetValue<string>(), ignoreCase: true);
            string actual;
            try
            {
                var items = EndpointParser.BuildWorkItemsFromCli(
                    mode,
                    Golden.Strings(c["origin"]),
                    Golden.Strings(c["target"]),
                    c["dryRun"]!.GetValue<bool>(),
                    c["deployCreateOnly"]!.GetValue<bool>());
                actual = new JsonArray([.. items.Select(i => (JsonNode)new JsonObject
                {
                    ["target"] = i.Target?.Label(),
                    ["file"] = i.File is null ? null : PyPath.AsPosix(i.File),
                    ["origin"] = i.Origin?.Label(),
                })]).ToJsonString();
            }
            catch (ParseException exc)
            {
                actual = "error: " + exc.Message;
            }

            var expected = c["error"] is { } err ? "error: " + err.GetValue<string>() : c["items"]!.ToJsonString();
            if (actual != expected)
            {
                failures.Add($"{name}\n  expected {expected}\n  actual   {actual}");
            }
        }

        Assert.Empty(failures);
    }

    [Fact]
    public void ArgvAndPathHelpers_MatchPython()
    {
        var data = Golden.Load("parsing/cases.json");
        foreach (var c in data["rejoinArgv"]!.AsArray())
        {
            Assert.Equal(Golden.Strings(c!["expected"]), EndpointParser.RejoinSpacedCsvArgv(Golden.Strings(c["argv"])!));
        }

        foreach (var c in data["sanitize"]!.AsArray())
        {
            Assert.Equal(c!["expected"]!.GetValue<string>(), LocalPaths.SanitizeDownloadFilename(c["name"]!.GetValue<string>()));
        }

        foreach (var c in data["defaultDownloadPaths"]!.AsArray())
        {
            Assert.Equal(
                Golden.Strings(c!["expected"]),
                LocalPaths.DefaultDownloadPaths(Golden.Strings(c["names"])!, c["extension"]!.GetValue<string>()));
        }

        foreach (var c in data["ensureKindPathSuffix"]!.AsArray())
        {
            var actual = LocalPaths.EnsureKindPathSuffix(
                c!["path"]!.GetValue<string>(), c["canonical"]!.GetValue<string>(), Golden.Strings(c["accepted"]));
            Assert.Equal(c["expected"]!.GetValue<string>(), PyPath.AsPosix(actual));
        }
    }

    [Fact]
    public void Expand_MatchesPython()
    {
        foreach (var node in Golden.Load("parsing/cases.json")["expand"]!.AsArray())
        {
            var c = node!.AsObject();
            var rows = c["rows"]!.AsArray().Select(r => r!.AsObject()).ToList();
            var filter = c["filter"]?.GetValue<string>();
            Target[] targets = [new("11111111-1111-1111-1111-111111111111", Wildcard: true), new("44444444-4444-4444-4444-444444444444", "22222222-2222-2222-2222-222222222222")];
            if (c["error"] is { } err)
            {
                var exc = Assert.Throws<ExpandException>(() => RemoteExpand.ExpandTargets(targets, _ => rows, filter, "Notebook"));
                Assert.Equal(err.GetValue<string>(), exc.Message);
            }
            else
            {
                var expanded = RemoteExpand.ExpandTargets(targets, _ => rows, filter, "Notebook");
                Assert.Equal(Golden.Strings(c["expected"]), expanded.Select(t => t.Label()).ToList());
            }
        }

        Assert.Empty(RemoteExpand.ExpandTargets([], NoList, null, "Notebook"));
    }

    [Fact]
    public void GuidMap_MatchesPython()
    {
        var data = Golden.Load("guid_map/cases.json");
        var mapping = data["mapping"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
        var definition = data["definition"]!.AsObject();
        var before = definition.ToJsonString();

        var (remapped, count) = GuidMap.ApplyToDefinition(definition, mapping);

        Assert.Equal(data["count"]!.GetValue<int>(), count);
        Assert.True(JsonNode.DeepEquals(data["remapped"], remapped), remapped.ToJsonString());
        Assert.Equal(before, definition.ToJsonString());

        foreach (var c in data["texts"]!.AsArray())
        {
            var (text, n) = GuidMap.ReplaceGuidsInText(c!["text"]!.GetValue<string>(), mapping);
            Assert.Equal(c["expected"]!.GetValue<string>(), text);
            Assert.Equal(c["count"]!.GetValue<int>(), n);
        }
    }

    [Fact]
    public void DefinitionPartErrors_MatchPython()
    {
        var latin1 = Encoding.Latin1;
        foreach (var node in Golden.Load("guid_map/cases.json")["partErrors"]!.AsArray())
        {
            var c = node!.AsObject();
            var error = c["error"]?.GetValue<string>();
            if (c["encode"] is { } encode)
            {
                var path = encode.GetValue<string>();
                if (error is null)
                {
                    DefinitionParts.EncodePart(path, "x"u8.ToArray());
                }
                else
                {
                    Assert.Equal(error, Assert.Throws<DefinitionPartsException>(() => DefinitionParts.EncodePart(path, [])).Message);
                }

                continue;
            }

            var part = c["decode"]!.DeepClone();
            if (error is null)
            {
                var (path, payload) = DefinitionParts.DecodePart(part);
                Assert.Equal(c["path"]!.GetValue<string>(), path);
                Assert.Equal(c["payload"]!.GetValue<string>(), latin1.GetString(payload));
            }
            else
            {
                Assert.Equal(error, Assert.Throws<DefinitionPartsException>(() => DefinitionParts.DecodePart(part)).Message);
            }
        }
    }

    [Fact]
    public void ManifestSavedByPython_LoadsAndRoundTripsUnchanged()
    {
        using var tmp = new TempDir();
        var path = tmp.Combine("packs", "pack.ftdep");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Golden.PathOf("manifest/packs/pack.ftdep"), path);

        var loaded = Manifest.Load(path);
        Assert.Equal(4, loaded.Entries.Count);
        Assert.Equal(tmp.Combine("src", "etl.ipynb"), loaded.Entries[0].File);
        Assert.Equal("Café \"ETL\" \\ ✓ 😀", loaded.Entries[0].DisplayName);
        Assert.Equal(tmp.Combine("packs", "entry.json"), loaded.Entries[0].Remap);
        Assert.Null(loaded.Entries[1].ItemId);
        Assert.True(loaded.Entries[2].HasOrigin);
        Assert.Equal(tmp.Combine("maps", "prod.json"), loaded.Remap);

        var (_, written) = Manifest.Save(path, loaded);
        Assert.False(written);

        var meta = Golden.Load("manifest/cases.json");
        Assert.Equal(meta["inspectLine"]!.GetValue<string>(), Manifest.FormatInspectLine(loaded, path));
    }

    [Fact]
    public void ManifestSave_ProducesPythonBytes()
    {
        using var tmp = new TempDir();
        var path = tmp.Combine("packs", "pack.ftdep");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Golden.PathOf("manifest/packs/pack.ftdep"), path);
        var loaded = Manifest.Load(path);

        var copy = tmp.Combine("packs", "copy.ftdep");
        var (_, written) = Manifest.Save(copy, loaded);

        Assert.True(written);
        Assert.Equal(
            File.ReadAllText(Golden.PathOf("manifest/packs/pack.ftdep")).ReplaceLineEndings("\n"),
            File.ReadAllText(copy).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void ManifestLoadErrors_MatchPython()
    {
        using var tmp = new TempDir();
        var path = tmp.Combine("bad.ftdep");
        var failures = new List<string>();
        foreach (var node in Golden.Load("manifest/cases.json")["errors"]!.AsArray())
        {
            var c = node!.AsObject();
            File.WriteAllText(path, c["json"]!.GetValue<string>());
            var expected = c["error"]!.GetValue<string>().Replace("{path}", path, StringComparison.Ordinal);
            string actual;
            try
            {
                Manifest.Load(path);
                actual = string.Empty;
            }
            catch (ManifestException exc)
            {
                actual = exc.Message;
            }

            if (actual != expected)
            {
                failures.Add($"{c["name"]}\n  expected {expected}\n  actual   {actual}");
            }
        }

        Assert.Empty(failures);
    }

    [Fact]
    public void NotebookPackAndDependencies_MatchPython()
    {
        var data = Golden.Load("notebook/cases.json");
        var remote = data["remote"]!.AsObject();
        foreach (var node in data["cases"]!.AsArray())
        {
            var c = node!.AsObject();
            var input = JsonNode.Parse(c["input"]!.GetValue<string>())!.AsObject();
            var normalized = NotebookDefinition.NormalizeIpynb(input);
            var generated = 0;
            var cells = normalized["cells"]!.AsArray();
            for (var i = 0; i < cells.Count; i++)
            {
                var before = input["cells"]![i]!["id"]?.ToJsonString();
                if (cells[i]!["id"]?.ToJsonString() != before)
                {
                    generated++;
                    cells[i]!["id"] = "<generated>";
                }
            }

            Assert.Equal(c["packed"]!.GetValue<string>(), PyJson.DumpsCompact(normalized));
            Assert.Equal(c["generatedIds"]!.GetValue<int>(), generated);
            Assert.True(JsonNode.DeepEquals(c["stripped"], NotebookDefinition.StripPreservedDependencies(input)));
            var (merged, preserved) = NotebookDefinition.MergeRemoteDependencies(input, remote);
            Assert.True(JsonNode.DeepEquals(c["merged"], merged), merged.ToJsonString());
            Assert.Equal(Golden.Strings(c["preserved"]), preserved);
        }
    }
}
