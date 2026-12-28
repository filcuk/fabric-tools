using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Sync;

namespace FabricTools.Xmla;

/// <summary>Semantic-model RLS role members over XMLA: addresses, preflight and limits (mirrors <c>fabric_tools.xmla_roles</c>).</summary>
public static class XmlaRoles
{
    public const string TimeoutEnv = "FABRIC_TOOLS_XMLA_TIMEOUT";
    public const string ConnectTimeoutEnv = "FABRIC_TOOLS_XMLA_CONNECT_TIMEOUT";
    public const double DefaultTimeoutSeconds = 25;
    public const double DefaultConnectTimeoutSeconds = 15;

    private static readonly string[] OwnerClaims = ["oid", "upn", "preferred_username", "unique_name"];

    public static bool IsPersonalWorkspace(string? workspaceType = null, string? displayName = null) =>
        string.Equals(workspaceType, "personal", StringComparison.OrdinalIgnoreCase)
        || (displayName ?? string.Empty).Trim().ToLowerInvariant() is "my workspace" or "myworkspace";

    /// <summary>
    /// <c>powerbi://</c> data source. Personal workspaces need the v2 URL (the v1 one hangs in client libraries), built from
    /// the tenant id and the owner's object id or UPN.
    /// </summary>
    public static string WorkspaceConnection(string displayName, string? workspaceType = null, string? tenantId = null, string? owner = null)
    {
        if (IsPersonalWorkspace(workspaceType, displayName))
        {
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(owner))
            {
                throw new XmlaRolesException(
                    "Personal workspace (My workspace) XMLA requires tenant id and owner UPN or object id from the signed-in token. "
                    + "The workspace must also be on Premium / PPU / Fabric capacity with XMLA read/write enabled.",
                    "personal_workspace_xmla");
            }

            return $"powerbi://api.powerbi.com/v2.0/{tenantId.Trim()}/home/myworkspace/{Uri.EscapeDataString(owner.Trim())}";
        }

        return "powerbi://api.powerbi.com/v1.0/myorg/" + string.Join('/', displayName.Split('/').Select(Uri.EscapeDataString));
    }

    /// <summary>
    /// AMO connection string. The model name is quoted when it holds separators: names are free text, and an unquoted
    /// <c>;Data Source=…</c> in one could redirect the signed-in token.
    /// </summary>
    public static string ConnectionString(string dataSource, string databaseName, int connectTimeoutSeconds) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Data Source={Quote(dataSource)};Initial Catalog={Quote(databaseName)};Connect Timeout={connectTimeoutSeconds}");

    private static string Quote(string value) =>
        value.AsSpan().IndexOfAny(";\"'=") >= 0 || value.Trim() != value
            ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : value;

    /// <summary>JWT payload without signature verification; empty when the token is not a JWT.</summary>
    public static JsonObject AccessTokenClaims(string accessToken)
    {
        var parts = accessToken.Split('.');
        if (parts.Length < 2)
        {
            return [];
        }

        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload += new string('=', (4 - (payload.Length % 4)) % 4);
        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload))) as JsonObject ?? [];
        }
        catch (Exception exc) when (exc is FormatException or JsonException)
        {
            return [];
        }
    }

    /// <summary>Tenant id and owner (object id preferred, then UPN) for the personal-workspace URL.</summary>
    public static (string TenantId, string Owner) PersonalWorkspaceOwner(string accessToken)
    {
        var claims = AccessTokenClaims(accessToken);
        var owner = OwnerClaims
            .Select(name => ItemNames.StringOf(claims[name]))
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));
        if (ItemNames.StringOf(claims["tid"]) is not { } tenantId || string.IsNullOrWhiteSpace(tenantId))
        {
            throw new XmlaRolesException(
                "Access token has no tenant id (tid); cannot build My workspace XMLA URL.", "personal_workspace_xmla");
        }

        if (string.IsNullOrWhiteSpace(owner))
        {
            throw new XmlaRolesException(
                "Access token has no UPN/object id; cannot build My workspace XMLA URL.", "personal_workspace_xmla");
        }

        return (tenantId.Trim(), owner.Trim());
    }

    /// <summary>Fail early when the workspace has no capacity; AMO would only report an opaque authentication failure.</summary>
    public static void EnsureWorkspaceSupportsXmla(JsonObject workspace)
    {
        if (!string.IsNullOrWhiteSpace(ItemNames.StringOf(workspace["capacityId"])))
        {
            return;
        }

        var name = ItemNames.Truthy(workspace["displayName"]) ?? ItemNames.Truthy(workspace["name"]) ?? "workspace";
        throw new XmlaRolesException(
            IsPersonalWorkspace(ItemNames.StringOf(workspace["type"]), name)
                ? $"Personal workspace '{name}' is not assigned to a Premium / PPU / Fabric capacity (capacityId is empty). "
                    + "XMLA role membership requires a capacity with XMLA read/write enabled. Assign a capacity in workspace settings, "
                    + "or target a capacity-backed shared workspace."
                : $"Workspace '{name}' has no capacityId; XMLA is only available on Premium / PPU / Fabric capacities "
                    + "with XMLA read/write enabled.",
            "xmla_capacity_required");
    }

    public static double ResolveTimeoutSeconds(Func<string, string?>? getEnv = null) =>
        SecondsFrom(TimeoutEnv, DefaultTimeoutSeconds, getEnv);

    /// <summary>Connect limit in whole seconds, clamped to 5–600 and kept 5 seconds below the overall limit.</summary>
    public static int ResolveConnectTimeoutSeconds(double overall, Func<string, string?>? getEnv = null)
    {
        var value = SecondsFrom(ConnectTimeoutEnv, DefaultConnectTimeoutSeconds, getEnv);
        return (int)Math.Clamp(Math.Min(value, Math.Max(5, overall - 5)), 5, 600);
    }

    private static double SecondsFrom(string name, double fallback, Func<string, string?>? getEnv)
    {
        var raw = (getEnv ?? Environment.GetEnvironmentVariable)(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
        {
            throw new XmlaRolesException($"{name} must be a positive number of seconds (got {PyRepr.Str(raw)}).", "invalid_timeout");
        }

        return value > 0
            ? value
            : throw new XmlaRolesException($"{name} must be > 0 (got {PyJson.FloatRepr(value)}).", "invalid_timeout");
    }

    /// <summary>
    /// Run one role operation under the hard limits. Under <c>FABRIC_TOOLS_ENDPOINT</c> the data source is
    /// <c>{endpoint}/xmla/{workspaceId}</c>, without the token-claim lookup for My workspace.
    /// </summary>
    public static XmlaRolesResult Invoke(
        IXmlaRoleClient client,
        XmlaRoleAction action,
        string workspaceId,
        string workspaceName,
        string? workspaceType,
        string databaseName,
        string accessToken,
        string? roleName = null,
        string? memberName = null,
        Action<string>? onStage = null,
        Func<string, string?>? getEnv = null,
        CancellationToken cancel = default)
    {
        var timeout = ResolveTimeoutSeconds(getEnv);
        var connectTimeout = ResolveConnectTimeoutSeconds(timeout, getEnv);
        var dataSource = ServiceEndpoints.Resolve(getEnv).XmlaDataSource(workspaceId);
        if (dataSource is null)
        {
            string? tenantId = null, owner = null;
            if (IsPersonalWorkspace(workspaceType, workspaceName))
            {
                (tenantId, owner) = PersonalWorkspaceOwner(accessToken);
            }

            dataSource = WorkspaceConnection(workspaceName, workspaceType, tenantId, owner);
        }

        var request = new XmlaRolesRequest
        {
            Action = action,
            WorkspaceName = workspaceName,
            DatabaseName = databaseName,
            DataSource = dataSource,
            AccessToken = accessToken,
            ConnectTimeoutSeconds = connectTimeout,
            RoleName = roleName,
            MemberName = memberName,
        };
        return XmlaWatchdog.Run(
            enterStage => client.Run(request, enterStage),
            TimeSpan.FromSeconds(connectTimeout),
            TimeSpan.FromSeconds(Math.Min(timeout, connectTimeout + 5)),
            onStage,
            cancel);
    }
}
