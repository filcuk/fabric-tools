using FabricTools.Tom;
using FabricTools.Xmla;
using Microsoft.AnalysisServices.Tabular;

namespace FabricTools.Tests;

/// <summary>Declarative roles: the changes from current to wanted, and the compare views.</summary>
public class RolePlanTests
{
    private static readonly RoleSpec Readers = new(
        "Readers",
        "Everyone",
        ModelAccess.Read,
        [
            new TablePermissionSpec("Region", "[Country] = \"UK\""),
            new TablePermissionSpec("Employee", Columns: [new ColumnPermissionSpec("Email", MetadataAccess.None)]),
        ],
        [new MemberSpec("ann@contoso.com", "id-1", "AzureAD", "Auto")]);

    [Fact]
    public void SameRolesNeedNoChanges()
    {
        // Order, name case, empty descriptions and inherited (Default) settings do not count as differences.
        var wanted = new RoleSpec(
            "Readers",
            "Everyone",
            ModelAccess.Read,
            [
                new TablePermissionSpec("employee", Columns: [new ColumnPermissionSpec("EMAIL", MetadataAccess.None), new ColumnPermissionSpec("Name", MetadataAccess.Default)]),
                new TablePermissionSpec("Region", "[Country] = \"UK\""),
                new TablePermissionSpec("Salary"),
            ]);
        Assert.Empty(RolePlan.Diff([Readers, new RoleSpec("Admins", "", ModelAccess.Administrator)], [wanted, new RoleSpec("admins", ModelPermission: ModelAccess.Administrator) with { Name = "Admins" }]));
    }

    [Fact]
    public void NewRoleGetsEverything()
    {
        var changes = RolePlan.Diff([], [Readers], includeMembers: true);
        Assert.Equal<RoleChange>(
            [
                new CreateRole("Readers", "Everyone", ModelAccess.Read),
                new SetColumnMetadata("Readers", "Employee", "Email", MetadataAccess.None),
                new SetTableFilter("Readers", "Region", "[Country] = \"UK\""),
                new AddMember("Readers", "ann@contoso.com"),
            ],
            changes);
    }

    [Fact]
    public void MembersOnlyWhenIncludedAndListed()
    {
        var current = Readers with { Members = [new MemberSpec("bob@contoso.com")] };
        Assert.Empty(RolePlan.Diff([current], [Readers]));
        Assert.Empty(RolePlan.Diff([current], [Readers with { Members = null }], includeMembers: true));
        Assert.Equal<RoleChange>(
            [new RemoveMember("Readers", "bob@contoso.com"), new AddMember("Readers", "ann@contoso.com")],
            RolePlan.Diff([current], [Readers], includeMembers: true));
    }

    [Fact]
    public void PruneDeletesRolesNotInTheSource()
    {
        RoleSpec[] current = [Readers, new RoleSpec("Old")];
        Assert.Empty(RolePlan.Diff(current, [Readers]));
        Assert.Equal<RoleChange>([new DeleteRole("Old")], RolePlan.Diff(current, [Readers], prune: true));
    }

    [Fact]
    public void ChangedRoleGetsOnlyTheDifferences()
    {
        var wanted = new RoleSpec(
            "readers",
            null,
            ModelAccess.ReadRefresh,
            [
                new TablePermissionSpec("Region", MetadataPermission: MetadataAccess.Read),
                new TablePermissionSpec("Salary", "FALSE()"),
            ]);
        Assert.Equal<RoleChange>(
            [
                new RenameRole("Readers", "readers"),
                new SetRoleProperties("readers", "", ModelAccess.ReadRefresh),
                new ClearTableSecurity("readers", "Employee"),
                new ClearTableFilter("readers", "Region"),
                new SetTableMetadata("readers", "Region", MetadataAccess.Read),
                new SetTableFilter("readers", "Salary", "FALSE()"),
            ],
            RolePlan.Diff([Readers], [wanted]));
    }

    [Fact]
    public void ColumnChanges()
    {
        var current = new RoleSpec("R", Tables: [new TablePermissionSpec("T", Columns: [new ColumnPermissionSpec("A", MetadataAccess.None), new ColumnPermissionSpec("B", MetadataAccess.None)])]);
        var wanted = new RoleSpec("R", Tables: [new TablePermissionSpec("T", Columns: [new ColumnPermissionSpec("B", MetadataAccess.Read), new ColumnPermissionSpec("C", MetadataAccess.None)])]);
        Assert.Equal<RoleChange>(
            [
                new SetColumnMetadata("R", "T", "A", MetadataAccess.Default),
                new SetColumnMetadata("R", "T", "B", MetadataAccess.Read),
                new SetColumnMetadata("R", "T", "C", MetadataAccess.None),
            ],
            RolePlan.Diff([current], [wanted]));
    }

    [Fact]
    public void CompareViewsMatchWhatApplyWouldChange()
    {
        var current = new[] { Readers, new RoleSpec("Old") };
        var wanted = new[] { Readers with { Members = null } };

        var (have, want) = RolePlan.CompareViews(current, wanted, includeMembers: true);
        Assert.Equal(want, have);

        var (pruned, _) = RolePlan.CompareViews(current, wanted, prune: true);
        Assert.Equal(["Old", "Readers"], pruned.Select(r => r.Name));

        var (withMembers, _) = RolePlan.CompareViews(current, [Readers with { Members = [] }], includeMembers: true);
        Assert.Equal(["ann@contoso.com"], withMembers.Single().Members!.Select(m => m.MemberName));
    }

    /// <summary>Applying the plan to a real TOM model and reading it back gives the wanted roles.</summary>
    [Fact]
    public void ApplyingThePlanReachesTheWantedState()
    {
        var model = new Database { Name = "Sales", CompatibilityLevel = 1600, Model = new Model() }.Model;
        foreach (var (name, columns) in new[] { ("Region", new[] { "Country" }), ("Employee", new[] { "Name", "Email" }), ("Salary", new[] { "Amount" }) })
        {
            var table = new Table { Name = name };
            foreach (var column in columns)
            {
                table.Columns.Add(new DataColumn { Name = column, DataType = DataType.String, SourceColumn = column });
            }

            model.Tables.Add(table);
        }

        RoleSpec[] start = [new RoleSpec("Old"), new RoleSpec("readers", Tables: [new TablePermissionSpec("Salary", MetadataPermission: MetadataAccess.None)])];
        TomRoleChanges.Apply(model, RolePlan.Diff([], start, includeMembers: true));

        RoleSpec[] wanted = [Readers with { Members = [new MemberSpec("ann@contoso.com")] }, new RoleSpec("Admins", ModelPermission: ModelAccess.Administrator, Members: [])];
        var read = model.Roles.Select(TomRoleClient.Snapshot).ToList();
        TomRoleChanges.Apply(model, RolePlan.Diff(read, wanted, prune: true, includeMembers: true));

        var after = model.Roles.Select(TomRoleClient.Snapshot).ToList();
        Assert.Equal(RolePlan.Normalize(wanted, includeMembers: true), RolePlan.Normalize(after, includeMembers: true));
        Assert.Empty(RolePlan.Diff(after, wanted, prune: true, includeMembers: true));
    }
}
