using System.Text.Json.Nodes;
using FabricTools.Xmla;
using Microsoft.AnalysisServices.Tabular;
using AccessToken = Microsoft.AnalysisServices.AccessToken;

namespace FabricTools.Tom;

/// <summary>Role members through the Tabular Object Model (replaces <c>xmla_role_members.ps1</c> and the SqlServer module).</summary>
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

        if (request.Action == XmlaRoleAction.List)
        {
            enterStage(XmlaStages.ListingRoles);
            var roles = model.Roles.Select(Snapshot).ToList();
            return new XmlaRolesResult(false, $"Listed {roles.Count} role(s).", roles);
        }

        var adding = request.Action == XmlaRoleAction.MemberAdd;
        enterStage(adding ? XmlaStages.AddingMember : XmlaStages.RemovingMember);
        var roleName = Required(request.RoleName, "roleName");
        var memberName = Required(request.MemberName, "member.memberName");
        var role = model.Roles.Find(roleName)
            ?? throw new XmlaRolesException($"Role '{roleName}' not found on model '{request.DatabaseName}'.", "role_not_found");
        var existing = role.Members.FirstOrDefault(m => string.Equals(m.MemberName, memberName, StringComparison.OrdinalIgnoreCase));
        if (adding == (existing is not null))
        {
            return new XmlaRolesResult(
                false,
                adding ? $"Member '{memberName}' already on role '{roleName}'." : $"Member '{memberName}' not on role '{roleName}'.",
                [Snapshot(role)]);
        }

        if (existing is null)
        {
            role.Members.Add(new ExternalModelRoleMember
            {
                MemberName = memberName,
                IdentityProvider = "AzureAD",
                MemberType = RoleMemberType.Auto,
            });
        }
        else
        {
            role.Members.Remove(existing);
        }

        enterStage(XmlaStages.Saving);
        try
        {
            model.SaveChanges();
        }
        catch (Exception exc)
        {
            var change = adding ? $"adding '{memberName}' to" : $"removing '{memberName}' from";
            throw new XmlaRolesException(
                $"SaveChanges failed while {change} role '{roleName}' on '{request.DatabaseName}': {exc.Message}",
                "save_failed",
                exc.ToString());
        }

        return new XmlaRolesResult(
            true,
            adding ? $"Added '{memberName}' to role '{roleName}'." : $"Removed '{memberName}' from role '{roleName}'.",
            [Snapshot(role)]);
    }

    private static string Required(string? value, string field) =>
        string.IsNullOrWhiteSpace(value) ? throw new XmlaRolesException($"Missing {field}.", "invalid_request") : value;

    private static JsonObject Snapshot(ModelRole role) => new()
    {
        ["name"] = role.Name,
        ["description"] = role.Description,
        ["members"] = new JsonArray([.. role.Members.Select(member => new JsonObject
        {
            ["memberName"] = member.MemberName,
            ["memberId"] = member.MemberID,
            ["identityProvider"] = (member as ExternalModelRoleMember)?.IdentityProvider ?? string.Empty,
            ["memberType"] = (member as ExternalModelRoleMember)?.MemberType.ToString() ?? string.Empty,
        })]),
    };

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
