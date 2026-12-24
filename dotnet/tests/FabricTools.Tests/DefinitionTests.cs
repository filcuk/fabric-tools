using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Definitions;

namespace FabricTools.Tests;

/// <summary>Ports of <c>tests/test_definition_parts.py</c> and <c>tests/test_guid_map.py</c>.</summary>
public class DefinitionTests
{
    private const string Src = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Dst = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string SrcUpper = "AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA";
    private const string Other = "cccccccc-cccc-cccc-cccc-cccccccccccc";

    [Fact]
    public void PackUnpack_RoundTripNested()
    {
        using var tmp = new TempDir();
        tmp.Write("Sales.SemanticModel/definition/model.tmdl", "model Sales\n");
        tmp.Write("Sales.SemanticModel/definition/tables/product.tmdl", "table Product\n");
        tmp.Write("Sales.SemanticModel/definition.pbism", "{\"version\":\"5.0\"}\n");
        File.WriteAllBytes(tmp.Combine("Sales.SemanticModel", "diagramLayout.json"), "{\"version\":\"1.1.0\"}"u8.ToArray());
        tmp.Write("Sales.SemanticModel/.platform", "{}");

        var parts = DefinitionParts.PackFolder(tmp.Combine("Sales.SemanticModel"));

        // Python sorts by lowercased posix path: '.' < '/' so definition.pbism precedes definition/...
        Assert.Equal(
            [".platform", "definition.pbism", "definition/model.tmdl", "definition/tables/product.tmdl", "diagramLayout.json"],
            parts.Select(p => p["path"]!.GetValue<string>()));
        Assert.All(parts, p => Assert.Equal(DefinitionParts.PayloadType, p["payloadType"]!.GetValue<string>()));

        var output = tmp.Combine("out.SemanticModel");
        DefinitionParts.UnpackParts([.. parts], output);
        Assert.Equal("table Product\n", File.ReadAllText(Path.Combine(output, "definition", "tables", "product.tmdl")));
        Assert.Equal("{\"version\":\"1.1.0\"}"u8.ToArray(), File.ReadAllBytes(Path.Combine(output, "diagramLayout.json")));
    }

    [Fact]
    public void PackDefinition_IncludesFormat()
    {
        using var tmp = new TempDir();
        tmp.Write("item/definition.pbism", "{}");
        var definition = DefinitionParts.PackDefinition(tmp.Combine("item"), format: "TMDL");
        Assert.Equal("TMDL", definition["format"]!.GetValue<string>());
        Assert.Single(definition["parts"]!.AsArray());
    }

    [Fact]
    public void UnpackDefinition_Object()
    {
        using var tmp = new TempDir();
        var definition = new JsonObject
        {
            ["parts"] = new JsonArray(DefinitionParts.EncodePart("a.txt", "hello"u8.ToArray())),
        };
        var dest = DefinitionParts.UnpackDefinition(definition, tmp.Combine("dest"));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(dest, "a.txt")));
    }

    [Fact]
    public void PackFolder_EmptyOrMissing()
    {
        using var tmp = new TempDir();
        Directory.CreateDirectory(tmp.Combine("empty"));
        Assert.Contains("no files", Assert.Throws<DefinitionPartsException>(() => DefinitionParts.PackFolder(tmp.Combine("empty"))).Message, StringComparison.Ordinal);
        Assert.Contains("not found", Assert.Throws<DefinitionPartsException>(() => DefinitionParts.PackFolder(tmp.Combine("missing"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unpack_RejectsEscapingDriveRoot()
    {
        using var tmp = new TempDir();
        JsonNode part = new JsonObject { ["path"] = "C:/escape.txt", ["payload"] = "eA==", ["payloadType"] = "InlineBase64" };
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<DefinitionPartsException>(() => DefinitionParts.UnpackParts([part], tmp.Combine("dest")));
        }
    }

    [Fact]
    public void LoadGuidMap_NormalizesCaseAndForms()
    {
        using var tmp = new TempDir();
        var path = tmp.Write("map.json", $"{{\"{SrcUpper}\": \"{{{Dst}}}\"}}");
        Assert.Equal(new Dictionary<string, string> { [Src] = Dst }, GuidMap.Load(path));
    }

    [Fact]
    public void LoadGuidMap_StripsBom()
    {
        using var tmp = new TempDir();
        var path = tmp.Combine("bom.json");
        File.WriteAllText(path, $"{{\"{Src}\": \"{Dst}\"}}", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal(Dst, GuidMap.Load(path)[Src]);
    }

    [Theory]
    [InlineData("{}", "map is empty")]
    [InlineData("[]", "expected a JSON object")]
    [InlineData("{\"not-a-guid\": \"" + Dst + "\"}", "invalid GUID for key in ")]
    [InlineData("{\"" + Src + "\": 5}", "value for '" + Src + "' must be a GUID string")]
    [InlineData("{\"" + Src + "\": \"" + Dst + "\", \"" + SrcUpper + "\": \"" + Other + "\"}", "duplicate key " + Src + " with conflicting values")]
    [InlineData("{", "invalid JSON in GUID map ")]
    public void LoadGuidMap_Errors(string json, string fragment)
    {
        using var tmp = new TempDir();
        var path = tmp.Write("bad.json", json);
        Assert.Contains(fragment, Assert.Throws<GuidMapException>(() => GuidMap.Load(path)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadGuidMap_ExactDuplicateKeyLastWins()
    {
        using var tmp = new TempDir();
        var path = tmp.Write("dup.json", $"{{\"{Src}\": \"{Other}\", \"{Src}\": \"{Dst}\"}}");
        Assert.Equal(Dst, GuidMap.Load(path)[Src]);
    }

    [Fact]
    public void ResolveGuidMaps_BroadcastPairAndMismatch()
    {
        using var tmp = new TempDir();
        var a = tmp.Write("a.json", $"{{\"{Src}\": \"{Dst}\"}}");
        var b = tmp.Write("b.json", $"{{\"{Src}\": \"{Other}\"}}");

        var broadcast = GuidMap.Resolve([a], 3);
        Assert.Equal(3, broadcast.Count);
        Assert.All(broadcast, s => Assert.Equal(Dst, s!.Mapping[Src]));

        var paired = GuidMap.Resolve([$"{a}, {b}"], 2);
        Assert.Equal(Other, paired[1]!.Mapping[Src]);

        Assert.Contains("mismatch", Assert.Throws<GuidMapException>(() => GuidMap.Resolve([a, b], 3)).Message, StringComparison.Ordinal);
        Assert.Equal([null, null], GuidMap.Resolve(null, 2));
        Assert.Throws<GuidMapException>(() => GuidMap.Resolve([a], 0));
    }

    [Fact]
    public void ReplaceGuids_CaseInsensitive()
    {
        var (output, count) = GuidMap.ReplaceGuidsInText($"notebookId=\"{SrcUpper}\" workspaceId=\"{Other}\"", new Dictionary<string, string> { [Src] = Dst });
        Assert.Equal(1, count);
        Assert.Contains(Dst, output, StringComparison.Ordinal);
        Assert.Contains(Other, output, StringComparison.Ordinal);
        Assert.DoesNotContain(SrcUpper, output, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfirmLine_SingleAndMixed()
    {
        var one = new GuidMapSpec("map.json", new Dictionary<string, string> { [Src] = Dst });
        var two = new GuidMapSpec("other.json", new Dictionary<string, string> { [Src] = Dst, [Other] = Dst });
        Assert.Null(GuidMap.ConfirmLine([null, null]));
        Assert.Equal("GUID remap: map.json (1 entry; source GUID → target GUID in definition text).", GuidMap.ConfirmLine([one, one]));
        Assert.Equal("GUID remaps: map.json (1); (none); other.json (2)", GuidMap.ConfirmLine([one, null, two]));
        Assert.Equal("GUID remaps: map.json (1); (none)", GuidMap.ConfirmLine([one, null]));
    }
}
