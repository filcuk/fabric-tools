using FabricTools.Tom;
using FabricTools.Xmla;
using Microsoft.AnalysisServices.Tabular;

namespace FabricTools.Tests;

/// <summary>Role changes on a TOM model built offline (no server; nothing is saved).</summary>
public class TomRoleChangesTests
{
    /// <summary>Tables <c>Region</c> (Country) and <c>Employee</c> (Name, Email); role <c>Readers</c> with one member.</summary>
    private static Model NewModel()
    {
        var database = new Database { Name = "Sales", CompatibilityLevel = 1600, Model = new Model() };
        var model = database.Model;
        model.Tables.Add(Table("Region", "Country"));
        model.Tables.Add(Table("Employee", "Name", "Email"));
        var readers = new ModelRole { Name = "Readers", ModelPermission = ModelPermission.Read };
        readers.Members.Add(new ExternalModelRoleMember { MemberName = "ann@contoso.com", IdentityProvider = "AzureAD", MemberType = RoleMemberType.Auto });
        model.Roles.Add(readers);
        return model;
    }

    private static Table Table(string name, params string[] columns)
    {
        var table = new Table { Name = name };
        foreach (var column in columns)
        {
            table.Columns.Add(new DataColumn { Name = column, DataType = DataType.String, SourceColumn = column });
        }

        return table;
    }

    private static RoleSpec Role(Model model, string name) => TomRoleClient.Snapshot(model.Roles.Find(name)!);

    [Fact]
    public void CreateSetAndRename()
    {
        var model = NewModel();
        var result = TomRoleChanges.Apply(model, [
            new CreateRole("Sales UK", "UK only", ModelAccess.Read),
            new SetTableFilter("Sales UK", "region", "[Country] = \"UK\""),
            new SetColumnMetadata("Sales UK", "Employee", "email", MetadataAccess.None),
            new SetRoleProperties("Sales UK", ModelPermission: ModelAccess.ReadRefresh),
            new RenameRole("sales uk", "UK"),
        ]);

        Assert.True(result.Changed);
        Assert.Equal(["UK"], result.Roles);
        Assert.Equal(
            [
                "Created role 'Sales UK' (Read).",
                "Set filter on 'region' for role 'Sales UK'.",
                "Set None access to 'Employee'[email] for role 'Sales UK'.",
                "Updated role 'Sales UK'.",
                "Renamed role 'sales uk' to 'UK'.",
            ],
            result.Messages);
        Assert.Equal(
            new RoleSpec(
                "UK",
                "UK only",
                ModelAccess.ReadRefresh,
                [
                    new TablePermissionSpec("Employee", Columns: [new ColumnPermissionSpec("Email", MetadataAccess.None)]),
                    new TablePermissionSpec("Region", "[Country] = \"UK\""),
                ],
                []),
            Role(model, "UK"));
    }

    [Fact]
    public void RepeatingAChangeIsANoOp()
    {
        var model = NewModel();
        RoleChange[] changes =
        [
            new SetTableFilter("Readers", "Region", "[Country] = \"UK\""),
            new SetTableMetadata("Readers", "Employee", MetadataAccess.None),
            new AddMember("Readers", "bob@contoso.com"),
            new SetRoleProperties("Readers", "Everyone", ModelAccess.Read),
        ];
        Assert.True(TomRoleChanges.Apply(model, changes).Changed);

        var again = TomRoleChanges.Apply(model, changes);
        Assert.False(again.Changed);
        Assert.Equal(
            [
                "Role 'Readers' already has this filter on 'Region'.",
                "Role 'Readers' already has None access to 'Employee'.",
                "Member 'bob@contoso.com' already on role 'Readers'.",
                "Role 'Readers' already has these settings.",
            ],
            again.Messages);
    }

    [Fact]
    public void ClearingRemovesEmptyTablePermissions()
    {
        var model = NewModel();
        TomRoleChanges.Apply(model, [
            new SetTableFilter("Readers", "Region", "[Country] = \"UK\""),
            new SetTableMetadata("Readers", "Region", MetadataAccess.Read),
            new SetColumnMetadata("Readers", "Employee", "Email", MetadataAccess.None),
        ]);

        // Clearing the filter keeps the table's object-level security, so the permission stays.
        TomRoleChanges.Apply(model, [new ClearTableFilter("Readers", "Region")]);
        Assert.Equal(
            [
                new TablePermissionSpec("Employee", Columns: [new ColumnPermissionSpec("Email", MetadataAccess.None)]),
                new TablePermissionSpec("Region", MetadataPermission: MetadataAccess.Read),
            ],
            Role(model, "Readers").Tables);

        // Back to Default leaves nothing on either table, so both permissions go.
        TomRoleChanges.Apply(model, [
            new SetTableMetadata("Readers", "Region", MetadataAccess.Default),
            new SetColumnMetadata("Readers", "Employee", "Email", MetadataAccess.Default),
        ]);
        Assert.Empty(Role(model, "Readers").Tables);

        var cleared = TomRoleChanges.Apply(model, [new ClearTableFilter("Readers", "Region"), new ClearTableSecurity("Readers", "Employee")]);
        Assert.False(cleared.Changed);
        Assert.Equal(["Role 'Readers' has no filter on 'Region'.", "Role 'Readers' has no permissions on 'Employee'."], cleared.Messages);
    }

    [Fact]
    public void ClearTableSecurityRemovesFilterAndObjectSecurity()
    {
        var model = NewModel();
        TomRoleChanges.Apply(model, [
            new SetTableFilter("Readers", "Employee", "[Name] = USERPRINCIPALNAME()"),
            new SetColumnMetadata("Readers", "Employee", "Email", MetadataAccess.None),
        ]);
        Assert.True(TomRoleChanges.Apply(model, [new ClearTableSecurity("Readers", "Employee")]).Changed);
        Assert.Empty(Role(model, "Readers").Tables);
    }

    [Fact]
    public void MembersAndDelete()
    {
        var model = NewModel();
        var result = TomRoleChanges.Apply(model, [new RemoveMember("readers", "ANN@contoso.com"), new RemoveMember("Readers", "ann@contoso.com")]);
        Assert.Equal(["Removed 'ANN@contoso.com' from role 'readers'.", "Member 'ann@contoso.com' not on role 'Readers'."], result.Messages);
        Assert.Empty(Role(model, "Readers").Members!);

        var deleted = TomRoleChanges.Apply(model, [new DeleteRole("Readers"), new DeleteRole("Readers")]);
        Assert.Equal(["Deleted role 'Readers'.", "Role 'Readers' does not exist."], deleted.Messages);
        Assert.Empty(deleted.Roles);
        Assert.Empty(model.Roles);
    }

    [Fact]
    public void StagesFollowTheChanges()
    {
        var stages = new List<string>();
        TomRoleChanges.Apply(NewModel(), [new AddMember("Readers", "bob@contoso.com"), new SetTableFilter("Readers", "Region", "TRUE()")], stages.Add);
        Assert.Equal([XmlaStages.AddingMember, XmlaStages.ApplyingChanges], stages);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public void FailuresNameTheProblem(RoleChange change, string code, string message)
    {
        var exc = Assert.Throws<XmlaRolesException>(() => TomRoleChanges.Apply(NewModel(), [change]));
        Assert.Equal((code, message), (exc.Code, exc.Message));
    }

    public static TheoryData<RoleChange, string, string> Failures => new()
    {
        { new CreateRole("readers"), "role_exists", "Role 'readers' already exists on the model." },
        { new CreateRole(" "), "invalid_request", "Missing role name." },
        { new RenameRole("Nope", "X"), "role_not_found", "Role 'Nope' not found on the model." },
        { new AddMember("Nope", "a@b.c"), "role_not_found", "Role 'Nope' not found on the model." },
        { new SetTableFilter("Readers", "Sales", "TRUE()"), "table_not_found", "Table 'Sales' not found on the model." },
        { new SetTableFilter("Readers", "Region", ""), "invalid_request", "Missing filter expression." },
        { new SetColumnMetadata("Readers", "Region", "City", MetadataAccess.None), "column_not_found", "Column 'City' not found on table 'Region'." },
    };

    [Fact]
    public void RenameOntoAnotherRoleFails()
    {
        var model = NewModel();
        TomRoleChanges.Apply(model, [new CreateRole("Writers")]);
        var exc = Assert.Throws<XmlaRolesException>(() => TomRoleChanges.Apply(model, [new RenameRole("Writers", "READERS")]));
        Assert.Equal("role_exists", exc.Code);

        // Changing only the case of a role's own name is a rename, not a clash.
        Assert.True(TomRoleChanges.Apply(model, [new RenameRole("Writers", "WRITERS")]).Changed);
        Assert.NotNull(model.Roles.Find("WRITERS"));
    }
}
