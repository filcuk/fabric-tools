namespace FabricTools.Xmla;

/// <summary>
/// Declarative roles: the <see cref="RoleChange"/>s that turn a model's current roles into the wanted ones, and the normalized
/// view both sides are compared in. Role, table and column names match case-insensitively, as in Analysis Services.
/// </summary>
/// <remarks>
/// Scope rules, shared by apply and compare:
/// <list type="bullet">
/// <item>Roles that are only on the model are left alone, unless <c>prune</c> is set (then they are deleted).</item>
/// <item>Members are only managed with <c>includeMembers</c>, and only for wanted roles whose <see cref="RoleSpec.Members"/> is set.</item>
/// <item>A wanted role's tables are its full state: tables, filters and object-level security not in the file are cleared.</item>
/// </list>
/// </remarks>
public static class RolePlan
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static List<RoleChange> Diff(IReadOnlyList<RoleSpec> current, IReadOnlyList<RoleSpec> wanted, bool prune = false, bool includeMembers = false)
    {
        var have = Normalize(current, includeMembers: true).ToDictionary(r => r.Name, Names);
        var changes = new List<RoleChange>();

        // Deletes first, so a pruned role's name is free for a wanted role (e.g. a case-only rename by hand).
        if (prune)
        {
            var keep = new HashSet<string>(wanted.Select(r => r.Name), Names);
            changes.AddRange(current.Where(r => !keep.Contains(r.Name)).OrderBy(r => r.Name, Names).Select(r => new DeleteRole(r.Name)));
        }

        foreach (var want in Normalize(wanted, includeMembers))
        {
            if (!have.TryGetValue(want.Name, out var role))
            {
                changes.Add(new CreateRole(want.Name, want.Description, want.ModelPermission));
                changes.AddRange(TableChanges(want.Name, [], want.Tables));
                changes.AddRange(MemberChanges(want.Name, [], want.Members));
                continue;
            }

            if (role.Name != want.Name)
            {
                changes.Add(new RenameRole(role.Name, want.Name));
            }

            var description = role.Description == want.Description ? null : want.Description ?? string.Empty;
            ModelAccess? permission = role.ModelPermission == want.ModelPermission ? null : want.ModelPermission;
            if (description is not null || permission is not null)
            {
                changes.Add(new SetRoleProperties(want.Name, description, permission));
            }

            changes.AddRange(TableChanges(want.Name, role.Tables, want.Tables));
            if (want.Members is not null)
            {
                changes.AddRange(MemberChanges(want.Name, role.Members ?? [], want.Members));
            }
        }

        return changes;
    }

    /// <summary>
    /// Roles in the form they are compared in: sorted by name; empty descriptions, filters and inherited (<c>Default</c>)
    /// object-level security dropped; members reduced to their names, or removed unless <paramref name="includeMembers"/>.
    /// With <paramref name="only"/>, roles not named there are left out (compare without <c>--prune</c>).
    /// </summary>
    public static List<RoleSpec> Normalize(IEnumerable<RoleSpec> roles, bool includeMembers, IEnumerable<string>? only = null)
    {
        var keep = only is null ? null : new HashSet<string>(only, Names);
        return [.. roles
            .Where(r => keep is null || keep.Contains(r.Name))
            .OrderBy(r => r.Name, Names)
            .Select(r => new RoleSpec(
                r.Name,
                string.IsNullOrEmpty(r.Description) ? null : r.Description,
                r.ModelPermission,
                [.. r.Tables.Select(NormalizeTable).OfType<TablePermissionSpec>().OrderBy(t => t.Table, Names)],
                includeMembers && r.Members is { } members
                    ? [.. members.Select(m => new MemberSpec(m.MemberName)).DistinctBy(m => m.MemberName, Names).OrderBy(m => m.MemberName, Names)]
                    : null))];
    }

    /// <summary>
    /// Both sides of a compare, normalized, in the scope apply would change: without <paramref name="prune"/> only the wanted roles,
    /// and model members only for roles whose wanted side lists them.
    /// </summary>
    public static (List<RoleSpec> Current, List<RoleSpec> Wanted) CompareViews(
        IReadOnlyList<RoleSpec> current, IReadOnlyList<RoleSpec> wanted, bool prune = false, bool includeMembers = false)
    {
        var want = Normalize(wanted, includeMembers);
        var byName = want.ToDictionary(r => r.Name, Names);
        var have = Normalize(current, includeMembers, prune ? null : want.Select(r => r.Name))
            .Select(r => byName.TryGetValue(r.Name, out var w) && w.Members is null ? r with { Members = null } : r)
            .ToList();
        return (have, want);
    }

    private static TablePermissionSpec? NormalizeTable(TablePermissionSpec table)
    {
        var columns = table.Columns
            .Where(c => c.MetadataPermission != MetadataAccess.Default)
            .OrderBy(c => c.Column, Names)
            .ToList();
        var filter = string.IsNullOrWhiteSpace(table.FilterExpression) ? null : table.FilterExpression;
        return filter is null && table.MetadataPermission == MetadataAccess.Default && columns.Count == 0
            ? null
            : new TablePermissionSpec(table.Table, filter, table.MetadataPermission, columns);
    }

    private static IEnumerable<RoleChange> TableChanges(string role, IReadOnlyList<TablePermissionSpec> current, IReadOnlyList<TablePermissionSpec> wanted)
    {
        var have = current.ToDictionary(t => t.Table, Names);
        var want = new HashSet<string>(wanted.Select(t => t.Table), Names);
        foreach (var gone in current.Where(t => !want.Contains(t.Table)))
        {
            yield return new ClearTableSecurity(role, gone.Table);
        }

        foreach (var table in wanted)
        {
            have.TryGetValue(table.Table, out var old);
            if (table.FilterExpression != old?.FilterExpression)
            {
                yield return table.FilterExpression is { } filter
                    ? new SetTableFilter(role, table.Table, filter)
                    : new ClearTableFilter(role, table.Table);
            }

            if (table.MetadataPermission != (old?.MetadataPermission ?? MetadataAccess.Default))
            {
                yield return new SetTableMetadata(role, table.Table, table.MetadataPermission);
            }

            var oldColumns = (old?.Columns ?? []).ToDictionary(c => c.Column, c => c.MetadataPermission, Names);
            var wantColumns = new HashSet<string>(table.Columns.Select(c => c.Column), Names);
            foreach (var column in oldColumns.Keys.Where(c => !wantColumns.Contains(c)).Order(Names))
            {
                yield return new SetColumnMetadata(role, table.Table, column, MetadataAccess.Default);
            }

            foreach (var column in table.Columns)
            {
                if (!oldColumns.TryGetValue(column.Column, out var access) || access != column.MetadataPermission)
                {
                    yield return new SetColumnMetadata(role, table.Table, column.Column, column.MetadataPermission);
                }
            }
        }
    }

    private static IEnumerable<RoleChange> MemberChanges(string role, IReadOnlyList<MemberSpec> current, IReadOnlyList<MemberSpec>? wanted)
    {
        if (wanted is null)
        {
            yield break;
        }

        var have = new HashSet<string>(current.Select(m => m.MemberName), Names);
        var want = new HashSet<string>(wanted.Select(m => m.MemberName), Names);
        foreach (var gone in current.Where(m => !want.Contains(m.MemberName)))
        {
            yield return new RemoveMember(role, gone.MemberName);
        }

        foreach (var member in wanted.Where(m => !have.Contains(m.MemberName)))
        {
            yield return new AddMember(role, member.MemberName);
        }
    }
}
