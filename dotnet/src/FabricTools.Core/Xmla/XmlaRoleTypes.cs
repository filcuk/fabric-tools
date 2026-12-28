namespace FabricTools.Xmla;

/// <summary>Role operation chosen on the command line (one semantic model at a time).</summary>
public enum XmlaRoleAction
{
    List,
    MemberAdd,
    MemberRemove,
    RoleCreate,
    RoleDelete,
    RoleRename,
    RoleSet,
    FilterSet,
    FilterClear,
    OlsSet,
    OlsClear,
}

/// <summary>XMLA role operation failure (mirrors <c>XmlaRolesError</c>); <see cref="Code"/> and <see cref="Stage"/> are shown to the user.</summary>
public sealed class XmlaRolesException(string message, string? code = null, string? detail = null, string? stage = null)
    : Exception(message)
{
    public string? Code { get; } = code;

    public string? Detail { get; } = detail;

    public string? Stage { get; } = stage;
}

/// <summary>Successful role operation; <paramref name="Roles"/> are printed as <c>{"roles": …}</c> (see <see cref="RoleJson"/>).</summary>
public sealed record XmlaRolesResult(bool Changed, string Message, IReadOnlyList<RoleSpec> Roles);

/// <summary>
/// One resolved role operation: read the roles when <see cref="Changes"/> is empty, else apply the changes in order and save once.
/// A class, not a record: a generated <c>ToString</c> would include the token.
/// </summary>
public sealed class XmlaRolesRequest
{
    public required string WorkspaceName { get; init; }

    public required string DatabaseName { get; init; }

    public required string DataSource { get; init; }

    public required string AccessToken { get; init; }

    public required int ConnectTimeoutSeconds { get; init; }

    public IReadOnlyList<RoleChange> Changes { get; init; } = [];

    public bool IsRead => Changes.Count == 0;
}

/// <summary>Tabular client boundary: TOM needs the Windows Desktop framework, so its implementation lives outside Core.</summary>
public interface IXmlaRoleClient
{
    /// <summary>
    /// Run one operation, calling <paramref name="enterStage"/> before each step. It throws once the caller has given up
    /// (timeout / Ctrl+C), so an abandoned run can never reach <see cref="XmlaStages.Saving"/>.
    /// </summary>
    XmlaRolesResult Run(XmlaRolesRequest request, Action<string> enterStage);
}

/// <summary>Stage names shared by the client, the watchdog and the spinner.</summary>
public static class XmlaStages
{
    public const string Connecting = "connecting";
    public const string LoadingModel = "loading_model";
    public const string ListingRoles = "listing_roles";
    public const string AddingMember = "adding_member";
    public const string RemovingMember = "removing_member";
    public const string ApplyingChanges = "applying_changes";
    public const string Saving = "saving";

    /// <summary>Spinner wording for a stage (unknown stages show with spaces).</summary>
    public static string ActionText(string stage) => stage switch
    {
        Connecting => "connecting via XMLA",
        LoadingModel => "loading model",
        ListingRoles => "listing roles",
        AddingMember => "adding role member",
        RemovingMember => "removing role member",
        ApplyingChanges => "applying role changes",
        Saving => "saving model changes",
        _ => stage.Replace('_', ' '),
    };
}
