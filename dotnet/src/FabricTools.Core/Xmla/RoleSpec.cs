using System.Text.Json.Nodes;
using FabricTools.Compat;

namespace FabricTools.Xmla;

/// <summary>What a role may do on the model (TOM <c>ModelPermission</c>).</summary>
public enum ModelAccess
{
    None,
    Read,
    ReadRefresh,
    Refresh,
    Administrator,
}

/// <summary>Object-level security on a table or column (TOM <c>MetadataPermission</c>); <c>Default</c> inherits.</summary>
public enum MetadataAccess
{
    Default,
    None,
    Read,
}

/// <summary>One role member (an Entra user or group for Power BI / Fabric models).</summary>
public sealed record MemberSpec(string MemberName, string? MemberId = null, string IdentityProvider = "", string MemberType = "");

/// <summary>Object-level security on one column.</summary>
public sealed record ColumnPermissionSpec(string Column, MetadataAccess MetadataPermission);

/// <summary>A role's permission on one table: a DAX row filter and / or object-level security. Equality compares columns by value.</summary>
public sealed record TablePermissionSpec(
    string Table,
    string? FilterExpression = null,
    MetadataAccess MetadataPermission = MetadataAccess.Default,
    IReadOnlyList<ColumnPermissionSpec>? Columns = null)
{
    public IReadOnlyList<ColumnPermissionSpec> Columns { get; init; } = Columns ?? [];

    public bool Equals(TablePermissionSpec? other) =>
        other is not null
        && Table == other.Table
        && FilterExpression == other.FilterExpression
        && MetadataPermission == other.MetadataPermission
        && Columns.SequenceEqual(other.Columns);

    public override int GetHashCode() => HashCode.Combine(Table, FilterExpression, MetadataPermission, Columns.Count);
}

/// <summary>
/// One model role. <see cref="Members"/> is <c>null</c> when membership is not part of the description (a roles file that
/// leaves members to each environment); read results always fill it. Equality compares tables and members by value.
/// </summary>
public sealed record RoleSpec(
    string Name,
    string? Description = null,
    ModelAccess ModelPermission = ModelAccess.Read,
    IReadOnlyList<TablePermissionSpec>? Tables = null,
    IReadOnlyList<MemberSpec>? Members = null)
{
    public IReadOnlyList<TablePermissionSpec> Tables { get; init; } = Tables ?? [];

    public bool Equals(RoleSpec? other) =>
        other is not null
        && Name == other.Name
        && Description == other.Description
        && ModelPermission == other.ModelPermission
        && Tables.SequenceEqual(other.Tables)
        && (Members is null ? other.Members is null : other.Members is not null && Members.SequenceEqual(other.Members));

    public override int GetHashCode() => HashCode.Combine(Name, Description, ModelPermission, Tables.Count, Members?.Count);
}

/// <summary>
/// JSON shape of roles, shared by <c>role list</c> output and roles files: <c>{"roles": [...]}</c> with camelCase keys.
/// Keys keep the order <c>role list</c> has always printed (<c>name</c>, <c>description</c>, <c>members</c>), new keys after.
/// </summary>
public static class RoleJson
{
    /// <summary><c>{"roles": [...]}</c>.</summary>
    public static JsonObject Document(IEnumerable<RoleSpec> roles) => new() { ["roles"] = new JsonArray([.. roles.Select(ToJson)]) };

    public static JsonObject ToJson(RoleSpec role)
    {
        var json = new JsonObject
        {
            ["name"] = role.Name,
            ["description"] = role.Description,
        };
        if (role.Members is { } members)
        {
            json["members"] = new JsonArray([.. members.Select(ToJson)]);
        }

        json["modelPermission"] = role.ModelPermission.ToString();
        json["tablePermissions"] = new JsonArray([.. role.Tables.Select(ToJson)]);
        return json;
    }

    private static JsonObject ToJson(MemberSpec member) => new()
    {
        ["memberName"] = member.MemberName,
        ["memberId"] = member.MemberId,
        ["identityProvider"] = member.IdentityProvider,
        ["memberType"] = member.MemberType,
    };

    private static JsonObject ToJson(TablePermissionSpec table) => new()
    {
        ["table"] = table.Table,
        ["filterExpression"] = table.FilterExpression,
        ["metadataPermission"] = table.MetadataPermission.ToString(),
        ["columnPermissions"] = new JsonArray([.. table.Columns.Select(column => (JsonNode)new JsonObject
        {
            ["column"] = column.Column,
            ["metadataPermission"] = column.MetadataPermission.ToString(),
        })]),
    };

    /// <summary>Roles from a <c>{"roles": [...]}</c> document. Unknown keys are ignored; bad values throw <see cref="RoleJsonException"/>.</summary>
    public static List<RoleSpec> FromDocument(JsonNode? document)
    {
        if (document is not JsonObject { } root || root["roles"] is not JsonArray roles)
        {
            throw new RoleJsonException("expected a JSON object with a \"roles\" array");
        }

        var result = new List<RoleSpec>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < roles.Count; i++)
        {
            var role = FromJson(roles[i], $"roles[{i}]");
            if (!seen.Add(role.Name))
            {
                throw new RoleJsonException($"roles[{i}]: duplicate role name {PyRepr.Str(role.Name)}");
            }

            result.Add(role);
        }

        return result;
    }

    public static RoleSpec FromJson(JsonNode? node, string where = "role")
    {
        var json = node as JsonObject ?? throw new RoleJsonException($"{where}: expected an object");
        var tables = OptionalArray(json, "tablePermissions", where)
            .Select((table, i) => TableFromJson(table, $"{where}.tablePermissions[{i}]"))
            .ToList();
        var duplicate = tables.GroupBy(t => t.Table, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new RoleJsonException($"{where}: table {PyRepr.Str(duplicate.Key)} is listed more than once");
        }

        return new RoleSpec(
            RequiredText(json, "name", where),
            OptionalText(json, "description", where),
            json["modelPermission"] is null ? ModelAccess.Read : Enum<ModelAccess>(json, "modelPermission", where),
            tables,
            json.ContainsKey("members")
                ? [.. OptionalArray(json, "members", where).Select((m, i) => MemberFromJson(m, $"{where}.members[{i}]"))]
                : null);
    }

    private static TablePermissionSpec TableFromJson(JsonNode? node, string where)
    {
        var json = node as JsonObject ?? throw new RoleJsonException($"{where}: expected an object");
        var columns = OptionalArray(json, "columnPermissions", where).Select((column, i) =>
        {
            var at = $"{where}.columnPermissions[{i}]";
            var obj = column as JsonObject ?? throw new RoleJsonException($"{at}: expected an object");
            return new ColumnPermissionSpec(RequiredText(obj, "column", at), Enum<MetadataAccess>(obj, "metadataPermission", at));
        }).ToList();
        return new TablePermissionSpec(
            RequiredText(json, "table", where),
            OptionalText(json, "filterExpression", where),
            json["metadataPermission"] is null ? MetadataAccess.Default : Enum<MetadataAccess>(json, "metadataPermission", where),
            columns);
    }

    private static MemberSpec MemberFromJson(JsonNode? node, string where)
    {
        var json = node as JsonObject ?? throw new RoleJsonException($"{where}: expected an object");
        return new MemberSpec(
            RequiredText(json, "memberName", where),
            OptionalText(json, "memberId", where),
            OptionalText(json, "identityProvider", where) ?? string.Empty,
            OptionalText(json, "memberType", where) ?? string.Empty);
    }

    private static JsonArray OptionalArray(JsonObject json, string key, string where) => json[key] switch
    {
        null => [],
        JsonArray array => array,
        _ => throw new RoleJsonException($"{where}.{key}: expected an array"),
    };

    private static string RequiredText(JsonObject json, string key, string where) =>
        OptionalText(json, key, where) is { Length: > 0 } text && text.Trim().Length > 0
            ? text
            : throw new RoleJsonException($"{where}.{key}: required");

    private static string? OptionalText(JsonObject json, string key, string where) => json[key] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => throw new RoleJsonException($"{where}.{key}: expected a string"),
    };

    private static T Enum<T>(JsonObject json, string key, string where)
        where T : struct, Enum
    {
        var text = OptionalText(json, key, where) ?? throw new RoleJsonException($"{where}.{key}: required");
        // Match names only: Enum.TryParse would also accept numbers such as "1".
        var name = System.Enum.GetNames<T>().FirstOrDefault(n => string.Equals(n, text.Trim(), StringComparison.OrdinalIgnoreCase));
        return name is not null
            ? System.Enum.Parse<T>(name)
            : throw new RoleJsonException(
                $"{where}.{key}: {PyRepr.Str(text)} is not one of {string.Join(", ", System.Enum.GetNames<T>())}");
    }
}

/// <summary>A roles document (file or service output) has an invalid shape or value.</summary>
public sealed class RoleJsonException(string message) : Exception(message);
