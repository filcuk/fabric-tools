using FabricTools.Xmla;
using Microsoft.AnalysisServices.Tabular;
using AccessToken = Microsoft.AnalysisServices.AccessToken;

namespace FabricTools.Tom;

/// <summary>Roles through the Tabular Object Model (replaces <c>xmla_role_members.ps1</c> and the SqlServer module).</summary>
public sealed class TomRoleClient : IXmlaRoleClient
{
    public XmlaRolesResult Run(XmlaRolesRequest request, Action<string> enterStage)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(enterStage);

        enterStage(XmlaStages.Connecting);
        using var server = new Server();
        try
        {
            server.AccessToken = new AccessToken(request.AccessToken, DateTimeOffset.UtcNow.AddHours(1), null);
            server.Connect(XmlaRoles.ConnectionString(request.DataSource, request.DatabaseName, request.ConnectTimeoutSeconds));
        }
        catch (Exception exc)
        {
            throw new XmlaRolesException(
                $"XMLA connect failed for '{request.DataSource}' / model '{request.DatabaseName}' (stage=connecting). "
                + "Confirm the workspace is on Premium/PPU/Fabric capacity with XMLA read/write "
                + $"(My workspace needs an assigned capacity). {exc.Message}",
                "connect_failed",
                exc.ToString());
        }

        try
        {
            return RunConnected(server, request, enterStage);
        }
        finally
        {
            Disconnect(server);
        }
    }

    private static XmlaRolesResult RunConnected(Server server, XmlaRolesRequest request, Action<string> enterStage)
    {
        enterStage(XmlaStages.LoadingModel);
        var database = server.Databases.FindByName(request.DatabaseName)
            ?? throw new XmlaRolesException(
                $"Semantic model '{request.DatabaseName}' not found on XMLA endpoint for workspace '{request.WorkspaceName}'.",
                "database_not_found");
        var model = database.Model
            ?? throw new XmlaRolesException($"No tabular model for '{request.DatabaseName}'.", "model_unavailable");

        if (request.IsRead)
        {
            enterStage(XmlaStages.ListingRoles);
            var roles = model.Roles.Select(Snapshot).ToList();
            return new XmlaRolesResult(false, $"Listed {roles.Count} role(s).", roles);
        }

        var applied = TomRoleChanges.Apply(model, request.Changes, enterStage);
        if (applied.Changed)
        {
            enterStage(XmlaStages.Saving);
            try
            {
                model.SaveChanges();
            }
            catch (Exception exc)
            {
                throw new XmlaRolesException(
                    $"SaveChanges failed while {Describe(request.Changes)} on '{request.DatabaseName}': {exc.Message}",
                    "save_failed",
                    exc.ToString());
            }
        }

        return new XmlaRolesResult(
            applied.Changed,
            string.Join(' ', applied.Messages),
            [.. applied.Roles.Select(name => model.Roles.Find(name)).OfType<ModelRole>().Select(Snapshot)]);
    }

    /// <summary>What a failed save was doing, e.g. <c>adding 'ann' to role 'Readers'</c> (one change) or <c>applying 3 role changes</c>.</summary>
    private static string Describe(IReadOnlyList<RoleChange> changes) => changes switch
    {
        [AddMember add] => $"adding '{add.Member}' to role '{add.Role}'",
        [RemoveMember remove] => $"removing '{remove.Member}' from role '{remove.Role}'",
        [var one] => $"applying a change to role '{one.Role}'",
        _ => $"applying {changes.Count} role changes",
    };

    /// <summary>A TOM role as a <see cref="RoleSpec"/> (tables and columns sorted by name).</summary>
    internal static RoleSpec Snapshot(ModelRole role) => new(
        role.Name,
        role.Description,
        Enum.Parse<ModelAccess>(role.ModelPermission.ToString()),
        [.. role.TablePermissions.OrderBy(t => t.Table?.Name, StringComparer.OrdinalIgnoreCase).Select(Snapshot)],
        [.. role.Members.Select(member => new MemberSpec(
            member.MemberName,
            member.MemberID,
            (member as ExternalModelRoleMember)?.IdentityProvider ?? string.Empty,
            (member as ExternalModelRoleMember)?.MemberType.ToString() ?? string.Empty))]);

    private static TablePermissionSpec Snapshot(TablePermission table) => new(
        table.Table?.Name ?? table.Name,
        string.IsNullOrWhiteSpace(table.FilterExpression) ? null : table.FilterExpression,
        Metadata(table.MetadataPermission),
        [.. table.ColumnPermissions
            .OrderBy(c => c.Column?.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new ColumnPermissionSpec(c.Column?.Name ?? c.Name, Metadata(c.MetadataPermission)))]);

    /// <summary>TOM and Core use the same names; parse by name so a reordered TOM enum cannot shift values.</summary>
    private static MetadataAccess Metadata(MetadataPermission value) =>
        Enum.Parse<MetadataAccess>(value.ToString());

    /// <summary>Best-effort: a failed disconnect must not turn a completed change into an error.</summary>
    private static void Disconnect(Server server)
    {
        try
        {
            if (server.Connected)
            {
                server.Disconnect();
            }
        }
        catch (Exception exc) when (exc is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(exc.Message);
        }
    }
}
