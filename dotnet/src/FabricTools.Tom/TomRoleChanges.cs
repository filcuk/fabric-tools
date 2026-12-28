using FabricTools.Xmla;
using Microsoft.AnalysisServices.Tabular;

namespace FabricTools.Tom;

/// <summary>Outcome of <see cref="TomRoleChanges.Apply"/>: whether anything changed, one line per change, and the roles touched.</summary>
public sealed record TomRoleChangesResult(bool Changed, IReadOnlyList<string> Messages, IReadOnlyList<string> Roles);

/// <summary>
/// Applies <see cref="RoleChange"/>s to an in-memory TOM <see cref="Model"/>, without saving. Kept apart from the connection so it
/// can be tested on a model built offline. A failing change throws <see cref="XmlaRolesException"/>; the caller must then not save.
/// </summary>
public static class TomRoleChanges
{
    public static TomRoleChangesResult Apply(Model model, IReadOnlyList<RoleChange> changes, Action<string>? enterStage = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(changes);

        var messages = new List<string>();
        var touched = new List<string>();
        var changed = false;
        foreach (var change in changes)
        {
            enterStage?.Invoke(change.Stage);
            var did = ApplyOne(model, change);
            changed |= did;
            messages.Add(did ? change.Applied : change.Unchanged);

            var name = change is RenameRole rename && did ? rename.NewName : change.Role;
            touched.RemoveAll(n => string.Equals(n, change.Role, StringComparison.OrdinalIgnoreCase));
            if (change is not DeleteRole && !touched.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                touched.Add(name);
            }
        }

        return new TomRoleChangesResult(changed, messages, touched);
    }

    private static bool ApplyOne(Model model, RoleChange change) => change switch
    {
        CreateRole create => Create(model, create),
        DeleteRole delete => FindRole(model, delete.Role) is { } role && Remove(model, role),
        RenameRole rename => Rename(model, rename),
        SetRoleProperties properties => SetProperties(RequireRole(model, properties.Role), properties),
        SetTableFilter filter => SetFilter(model, filter),
        ClearTableFilter clear => ClearFilter(model, clear),
        SetTableMetadata metadata => SetTableAccess(model, metadata),
        SetColumnMetadata column => SetColumnAccess(model, column),
        ClearTableSecurity clear => ClearTable(model, clear),
        AddMember add => Add(RequireRole(model, add.Role), add.Member),
        RemoveMember remove => Remove(RequireRole(model, remove.Role), remove.Member),
        _ => throw new XmlaRolesException($"Unsupported role change {change.GetType().Name}.", "invalid_request"),
    };

    private static bool Create(Model model, CreateRole create)
    {
        if (FindRole(model, Required(create.Role, "role name")) is not null)
        {
            throw new XmlaRolesException($"Role '{create.Role}' already exists on the model.", "role_exists");
        }

        model.Roles.Add(new ModelRole
        {
            Name = create.Role,
            Description = Blank(create.Description),
            ModelPermission = ToTom(create.ModelPermission),
        });
        return true;
    }

    private static bool Remove(Model model, ModelRole role)
    {
        model.Roles.Remove(role);
        return true;
    }

    private static bool Rename(Model model, RenameRole rename)
    {
        var role = RequireRole(model, rename.Role);
        var newName = Required(rename.NewName, "new role name");
        if (role.Name == newName)
        {
            return false;
        }

        if (FindRole(model, newName) is { } other && !ReferenceEquals(other, role))
        {
            throw new XmlaRolesException($"Cannot rename role '{rename.Role}': role '{newName}' already exists.", "role_exists");
        }

        role.Name = newName;
        return true;
    }

    private static bool SetProperties(ModelRole role, SetRoleProperties properties)
    {
        var changed = false;
        if (properties.Description is { } description && (role.Description ?? string.Empty) != description)
        {
            role.Description = Blank(description);
            changed = true;
        }

        if (properties.ModelPermission is { } access && role.ModelPermission != ToTom(access))
        {
            role.ModelPermission = ToTom(access);
            changed = true;
        }

        return changed;
    }

    private static bool SetFilter(Model model, SetTableFilter filter)
    {
        var role = RequireRole(model, filter.Role);
        var table = RequireTable(model, filter.Table);
        var expression = Required(filter.Expression, "filter expression");
        var permission = Permission(role, table) ?? AddPermission(role, table);
        if (permission.FilterExpression == expression)
        {
            return false;
        }

        permission.FilterExpression = expression;
        return true;
    }

    private static bool ClearFilter(Model model, ClearTableFilter clear)
    {
        var role = RequireRole(model, clear.Role);
        var table = RequireTable(model, clear.Table);
        if (Permission(role, table) is not { } permission || string.IsNullOrWhiteSpace(permission.FilterExpression))
        {
            return false;
        }

        permission.FilterExpression = null;
        DropIfEmpty(role, permission);
        return true;
    }

    private static bool SetTableAccess(Model model, SetTableMetadata metadata)
    {
        var role = RequireRole(model, metadata.Role);
        var table = RequireTable(model, metadata.Table);
        var wanted = ToTom(metadata.Access);
        var permission = Permission(role, table);
        if ((permission?.MetadataPermission ?? MetadataPermission.Default) == wanted)
        {
            return false;
        }

        permission ??= AddPermission(role, table);
        permission.MetadataPermission = wanted;
        DropIfEmpty(role, permission);
        return true;
    }

    private static bool SetColumnAccess(Model model, SetColumnMetadata metadata)
    {
        var role = RequireRole(model, metadata.Role);
        var table = RequireTable(model, metadata.Table);
        var column = table.Columns.FirstOrDefault(c => Same(c.Name, metadata.Column))
            ?? throw new XmlaRolesException($"Column '{metadata.Column}' not found on table '{table.Name}'.", "column_not_found");
        var wanted = ToTom(metadata.Access);
        var permission = Permission(role, table);
        var existing = permission?.ColumnPermissions.FirstOrDefault(c => ReferenceEquals(c.Column, column));
        if ((existing?.MetadataPermission ?? MetadataPermission.Default) == wanted)
        {
            return false;
        }

        permission ??= AddPermission(role, table);
        if (wanted == MetadataPermission.Default)
        {
            permission.ColumnPermissions.Remove(existing!);
        }
        else if (existing is null)
        {
            permission.ColumnPermissions.Add(new ColumnPermission { Column = column, MetadataPermission = wanted });
        }
        else
        {
            existing.MetadataPermission = wanted;
        }

        DropIfEmpty(role, permission);
        return true;
    }

    private static bool ClearTable(Model model, ClearTableSecurity clear)
    {
        var role = RequireRole(model, clear.Role);
        var table = RequireTable(model, clear.Table);
        if (Permission(role, table) is not { } permission)
        {
            return false;
        }

        role.TablePermissions.Remove(permission);
        return true;
    }

    private static bool Add(ModelRole role, string member)
    {
        var name = Required(member, "member name");
        if (role.Members.Any(m => Same(m.MemberName, name)))
        {
            return false;
        }

        role.Members.Add(new ExternalModelRoleMember
        {
            MemberName = name,
            IdentityProvider = "AzureAD",
            MemberType = RoleMemberType.Auto,
        });
        return true;
    }

    private static bool Remove(ModelRole role, string member)
    {
        var name = Required(member, "member name");
        if (role.Members.FirstOrDefault(m => Same(m.MemberName, name)) is not { } existing)
        {
            return false;
        }

        role.Members.Remove(existing);
        return true;
    }

    private static ModelRole? FindRole(Model model, string name) => model.Roles.FirstOrDefault(r => Same(r.Name, name));

    private static ModelRole RequireRole(Model model, string name) =>
        FindRole(model, Required(name, "role name"))
        ?? throw new XmlaRolesException($"Role '{name}' not found on the model.", "role_not_found");

    private static Table RequireTable(Model model, string name) =>
        model.Tables.FirstOrDefault(t => Same(t.Name, Required(name, "table name")))
        ?? throw new XmlaRolesException($"Table '{name}' not found on the model.", "table_not_found");

    private static TablePermission? Permission(ModelRole role, Table table) =>
        role.TablePermissions.FirstOrDefault(p => ReferenceEquals(p.Table, table));

    private static TablePermission AddPermission(ModelRole role, Table table)
    {
        var permission = new TablePermission { Table = table };
        role.TablePermissions.Add(permission);
        return permission;
    }

    /// <summary>A table permission with no filter and no object-level security does nothing; remove it so the model stays clean.</summary>
    private static void DropIfEmpty(ModelRole role, TablePermission permission)
    {
        if (string.IsNullOrWhiteSpace(permission.FilterExpression)
            && permission.MetadataPermission == MetadataPermission.Default
            && permission.ColumnPermissions.Count == 0)
        {
            role.TablePermissions.Remove(permission);
        }
    }

    private static string Required(string? value, string what) =>
        string.IsNullOrWhiteSpace(value) ? throw new XmlaRolesException($"Missing {what}.", "invalid_request") : value;

    private static string? Blank(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static ModelPermission ToTom(ModelAccess access) => Enum.Parse<ModelPermission>(access.ToString());

    private static MetadataPermission ToTom(MetadataAccess access) => Enum.Parse<MetadataPermission>(access.ToString());
}
