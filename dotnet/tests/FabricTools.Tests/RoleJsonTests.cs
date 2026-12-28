using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Xmla;

namespace FabricTools.Tests;

/// <summary>Roles JSON shared by <c>role list</c> output and roles files.</summary>
public class RoleJsonTests
{
    private static readonly RoleSpec Full = new(
        "Sales UK",
        "UK rows only",
        ModelAccess.ReadRefresh,
        [
            new TablePermissionSpec("Region", "[Country] = \"UK\""),
            new TablePermissionSpec("Employee", MetadataPermission: MetadataAccess.Read, Columns: [new ColumnPermissionSpec("Email", MetadataAccess.None)]),
        ],
        [new MemberSpec("ann@contoso.com", "id-1", "AzureAD", "Auto")]);

    [Fact]
    public void RoundTripsEveryField()
    {
        var text = PyJson.Dumps(RoleJson.Document([Full, new RoleSpec("Readers")]));
        var roles = RoleJson.FromDocument(JsonNode.Parse(text));
        Assert.Equal([Full, new RoleSpec("Readers")], roles);
    }

    [Fact]
    public void EqualityComparesListsByValue()
    {
        var copy = RoleJson.FromJson(RoleJson.ToJson(Full));
        Assert.Equal(Full, copy);
        Assert.NotEqual(Full, copy with { Tables = [.. copy.Tables.Take(1)] });
        Assert.NotEqual(Full, copy with { Members = null });
    }

    [Fact]
    public void DefaultsForAMinimalFile()
    {
        var role = Assert.Single(RoleJson.FromDocument(JsonNode.Parse("""{"roles": [{"name": "Readers", "tablePermissions": [{"table": "Region"}]}]}""")));
        Assert.Equal(ModelAccess.Read, role.ModelPermission);
        Assert.Null(role.Members);
        Assert.Equal(new TablePermissionSpec("Region"), Assert.Single(role.Tables));
    }

    [Fact]
    public void MembersKeyOnlyWhenManaged()
    {
        Assert.False(RoleJson.ToJson(new RoleSpec("Readers")).ContainsKey("members"));
        Assert.Empty(RoleJson.FromJson(JsonNode.Parse("""{"name": "Readers", "members": []}"""))!.Members!);
    }

    [Fact]
    public void EnumNamesIgnoreCase() =>
        Assert.Equal(
            ModelAccess.Administrator,
            RoleJson.FromJson(JsonNode.Parse("""{"name": "Admins", "modelPermission": "administrator"}""")).ModelPermission);

    [Theory]
    [InlineData("""{"role": []}""", "expected a JSON object with a \"roles\" array")]
    [InlineData("""{"roles": [{"description": "x"}]}""", "roles[0].name: required")]
    [InlineData("""{"roles": [{"name": " "}]}""", "roles[0].name: required")]
    [InlineData("""{"roles": [{"name": "A"}, {"name": "a"}]}""", "roles[1]: duplicate role name 'a'")]
    [InlineData("""{"roles": [{"name": "A", "modelPermission": "Write"}]}""", "roles[0].modelPermission: 'Write' is not one of None, Read, ReadRefresh, Refresh, Administrator")]
    [InlineData("""{"roles": [{"name": "A", "modelPermission": "1"}]}""", "roles[0].modelPermission: '1' is not one of")]
    [InlineData("""{"roles": [{"name": "A", "tablePermissions": {}}]}""", "roles[0].tablePermissions: expected an array")]
    [InlineData("""{"roles": [{"name": "A", "tablePermissions": [{"table": "T"}, {"table": "t"}]}]}""", "roles[0]: table 'T' is listed more than once")]
    [InlineData("""{"roles": [{"name": "A", "tablePermissions": [{"table": "T", "columnPermissions": [{"column": "C"}]}]}]}""", "roles[0].tablePermissions[0].columnPermissions[0].metadataPermission: required")]
    [InlineData("""{"roles": [{"name": "A", "members": [{"memberName": 5}]}]}""", "roles[0].members[0].memberName: expected a string")]
    public void RejectsBadDocuments(string json, string expected)
    {
        var exc = Assert.Throws<RoleJsonException>(() => RoleJson.FromDocument(JsonNode.Parse(json)));
        Assert.StartsWith(expected, exc.Message, StringComparison.Ordinal);
    }
}
