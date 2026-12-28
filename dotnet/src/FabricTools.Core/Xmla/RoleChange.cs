namespace FabricTools.Xmla;

/// <summary>
/// One change to a model's roles, applied in order by <see cref="IXmlaRoleClient"/>. <see cref="Applied"/> and
/// <see cref="Unchanged"/> are the result lines; a change that finds the model already in that state is a no-op.
/// Names match case-insensitively, as in Analysis Services.
/// </summary>
public abstract record RoleChange(string Role)
{
    /// <summary>Result line when the change was made.</summary>
    public abstract string Applied { get; }

    /// <summary>Result line when the model already matched.</summary>
    public abstract string Unchanged { get; }

    /// <summary>Lower-case plan wording for confirm and dry-run lines, e.g. <c>delete role "Sales" with its members and permissions</c>.</summary>
    public abstract string Planned { get; }

    /// <summary>Spinner stage while the change runs.</summary>
    public virtual string Stage => XmlaStages.ApplyingChanges;

    /// <summary>Result lines quote names in single quotes.</summary>
    protected static string Q(string text) => $"'{text}'";

    /// <summary>Plan lines quote names in double quotes, as the other confirm and dry-run lines do.</summary>
    protected static string D(string text) => $"\"{text}\"";
}

/// <summary>Add a role; fails when one with that name exists.</summary>
public sealed record CreateRole(string Role, string? Description = null, ModelAccess ModelPermission = ModelAccess.Read) : RoleChange(Role)
{
    public override string Applied => $"Created role {Q(Role)} ({ModelPermission}).";

    public override string Planned => $"create role {D(Role)} with {ModelPermission} permission";

    public override string Unchanged => Applied;
}

/// <summary>Remove a role with its permissions and members; a missing role is a no-op.</summary>
public sealed record DeleteRole(string Role) : RoleChange(Role)
{
    public override string Applied => $"Deleted role {Q(Role)}.";

    public override string Planned => $"delete role {D(Role)} with its members and permissions";

    public override string Unchanged => $"Role {Q(Role)} does not exist.";
}

/// <summary>Rename a role; fails when <see cref="NewName"/> is taken by another role.</summary>
public sealed record RenameRole(string Role, string NewName) : RoleChange(Role)
{
    public override string Applied => $"Renamed role {Q(Role)} to {Q(NewName)}.";

    public override string Planned => $"rename role {D(Role)} to {D(NewName)}";

    public override string Unchanged => $"Role {Q(Role)} is already named {Q(NewName)}.";
}

/// <summary>Set a role's description (<c>""</c> clears it) and / or model permission; <c>null</c> leaves a value as it is.</summary>
public sealed record SetRoleProperties(string Role, string? Description = null, ModelAccess? ModelPermission = null) : RoleChange(Role)
{
    public override string Applied => $"Updated role {Q(Role)}.";

    public override string Planned
    {
        get
        {
            var parts = new List<string>();
            if (Description is not null)
            {
                parts.Add(Description.Length == 0 ? "no description" : $"description {D(Description)}");
            }

            if (ModelPermission is { } access)
            {
                parts.Add($"{access} permission");
            }

            return $"set {string.Join(" and ", parts)} on role {D(Role)}";
        }
    }

    public override string Unchanged => $"Role {Q(Role)} already has these settings.";
}

/// <summary>Set the DAX row filter on a table (creates the table permission when needed).</summary>
public sealed record SetTableFilter(string Role, string Table, string Expression) : RoleChange(Role)
{
    public override string Applied => $"Set filter on {Q(Table)} for role {Q(Role)}.";

    public override string Planned => $"set filter on table {D(Table)} for role {D(Role)} to {Expression}";

    public override string Unchanged => $"Role {Q(Role)} already has this filter on {Q(Table)}.";
}

/// <summary>Remove the DAX row filter on a table; object-level security on it is kept.</summary>
public sealed record ClearTableFilter(string Role, string Table) : RoleChange(Role)
{
    public override string Applied => $"Cleared filter on {Q(Table)} for role {Q(Role)}.";

    public override string Planned => $"clear filter on table {D(Table)} for role {D(Role)}";

    public override string Unchanged => $"Role {Q(Role)} has no filter on {Q(Table)}.";
}

/// <summary>Object-level security on a table; <see cref="MetadataAccess.Default"/> removes the setting.</summary>
public sealed record SetTableMetadata(string Role, string Table, MetadataAccess Access) : RoleChange(Role)
{
    public override string Applied => $"Set {Access} access to {Q(Table)} for role {Q(Role)}.";

    public override string Planned => Access == MetadataAccess.Default
        ? $"clear object-level security on table {D(Table)} for role {D(Role)}"
        : $"set {Access} access to table {D(Table)} for role {D(Role)}";

    public override string Unchanged => $"Role {Q(Role)} already has {Access} access to {Q(Table)}.";
}

/// <summary>Object-level security on a column; <see cref="MetadataAccess.Default"/> removes the setting.</summary>
public sealed record SetColumnMetadata(string Role, string Table, string Column, MetadataAccess Access) : RoleChange(Role)
{
    public override string Applied => $"Set {Access} access to {Q(Table)}[{Column}] for role {Q(Role)}.";

    public override string Planned => Access == MetadataAccess.Default
        ? $"clear object-level security on column {D(Table)}[{Column}] for role {D(Role)}"
        : $"set {Access} access to column {D(Table)}[{Column}] for role {D(Role)}";

    public override string Unchanged => $"Role {Q(Role)} already has {Access} access to {Q(Table)}[{Column}].";
}

/// <summary>Remove everything the role sets on a table: filter, table and column object-level security.</summary>
public sealed record ClearTableSecurity(string Role, string Table) : RoleChange(Role)
{
    public override string Applied => $"Cleared permissions on {Q(Table)} for role {Q(Role)}.";

    public override string Planned => $"clear the filter and object-level security on table {D(Table)} for role {D(Role)}";

    public override string Unchanged => $"Role {Q(Role)} has no permissions on {Q(Table)}.";
}

/// <summary>Add an Entra (AzureAD) user or group to a role.</summary>
public sealed record AddMember(string Role, string Member) : RoleChange(Role)
{
    public override string Applied => $"Added {Q(Member)} to role {Q(Role)}.";

    public override string Planned => $"add member {D(Member)} to role {D(Role)}";

    public override string Unchanged => $"Member {Q(Member)} already on role {Q(Role)}.";

    public override string Stage => XmlaStages.AddingMember;
}

/// <summary>Remove a member from a role.</summary>
public sealed record RemoveMember(string Role, string Member) : RoleChange(Role)
{
    public override string Applied => $"Removed {Q(Member)} from role {Q(Role)}.";

    public override string Planned => $"remove member {D(Member)} from role {D(Role)}";

    public override string Unchanged => $"Member {Q(Member)} not on role {Q(Role)}.";

    public override string Stage => XmlaStages.RemovingMember;
}
