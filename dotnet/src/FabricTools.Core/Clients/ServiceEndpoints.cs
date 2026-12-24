using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Compat;

namespace FabricTools.Clients;

/// <summary>Invalid <c>FABRIC_TOOLS_ENDPOINT</c> / <c>FABRIC_TOOLS_TOKEN</c> configuration.</summary>
public sealed class EndpointException(string message) : Exception(message);

/// <summary>
/// Service addresses for one run, resolved once (mirrors <c>fabric_tools.endpoint</c>). When
/// <c>FABRIC_TOOLS_ENDPOINT</c> is set, Fabric, Power BI and XMLA are all redirected to that loopback
/// base URL, no Azure credential is created and <see cref="Token"/> is sent as the bearer token.
/// Unset or empty keeps the real services.
/// </summary>
public sealed record ServiceEndpoints
{
    public const string EndpointEnv = "FABRIC_TOOLS_ENDPOINT";
    public const string TokenEnv = "FABRIC_TOOLS_TOKEN";

    private static readonly HashSet<string> LoopbackHosts = new(StringComparer.Ordinal) { "127.0.0.1", "::1", "localhost" };

    private ServiceEndpoints(string? @override, string? token)
    {
        Override = @override;
        Token = token;
    }

    /// <summary>Real Fabric and Power BI services (no override).</summary>
    public static ServiceEndpoints Default { get; } = new(null, null);

    /// <summary>The validated override base URL (no trailing slash), or <c>null</c>.</summary>
    public string? Override { get; }

    /// <summary>Fake bearer token sent under the override (<c>null</c> without one).</summary>
    public string? Token { get; }

    public bool IsOverridden => Override is not null;

    public string FabricBaseUrl => Override is null ? FabricClient.DefaultBaseUrl : $"{Override}/v1";

    public string PowerBiBaseUrl => Override is null ? PowerBiClient.DefaultBaseUrl : $"{Override}/v1.0/myorg";

    /// <summary><c>{endpoint}/xmla/{workspaceId}</c> under the override, else <c>null</c> (caller builds <c>powerbi://</c>).</summary>
    public string? XmlaDataSource(string workspaceId) =>
        Override is null ? null : $"{Override}/xmla/{Uri.EscapeDataString(workspaceId.Trim())}";

    /// <summary>One-line notice for change prompts when the override is active.</summary>
    public string? ConfirmNote => Override is null ? null : $"Local endpoint {Override} ({EndpointEnv}); no Azure sign-in.";

    /// <summary>Resolve from the environment. Throws <see cref="EndpointException"/> on an invalid value; never falls back.</summary>
    public static ServiceEndpoints Resolve(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var raw = (getEnv(EndpointEnv) ?? string.Empty).Trim();
        var token = (getEnv(TokenEnv) ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return token.Length > 0
                ? throw new EndpointException($"{TokenEnv} is only allowed with {EndpointEnv}.")
                : Default;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.Host.Length == 0)
        {
            throw new EndpointException($"{EndpointEnv} must be an absolute http or https URL (got {PyRepr.Str(raw)}).");
        }

        var host = uri.Host.Trim('[', ']').ToLowerInvariant();
        if (!LoopbackHosts.Contains(host))
        {
            throw new EndpointException(
                $"{EndpointEnv} must point at a loopback host (127.0.0.1, ::1 or localhost); got {PyRepr.Str(host)}.");
        }

        if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new EndpointException($"{EndpointEnv} must not contain a query or fragment (got {PyRepr.Str(raw)}).");
        }

        return new ServiceEndpoints(raw.TrimEnd('/'), token.Length > 0 ? token : FakeJwt());
    }

    /// <summary>Like <see cref="Resolve"/>, but <c>null</c> instead of throwing (for reports that must still render).</summary>
    public static ServiceEndpoints? TryResolve(Func<string, string?>? getEnv = null)
    {
        try
        {
            return Resolve(getEnv);
        }
        catch (EndpointException)
        {
            return null;
        }
    }

    /// <summary>Unsigned JWT (<c>alg: none</c>) with zero <c>tid</c>/<c>oid</c>; byte-identical to the Python token.</summary>
    private static string FakeJwt()
    {
        var header = new JsonObject { ["alg"] = "none", ["typ"] = "JWT" };
        var claims = new JsonObject
        {
            ["aud"] = "fabric-tools-local",
            ["tid"] = "00000000-0000-0000-0000-000000000000",
            ["oid"] = "00000000-0000-0000-0000-000000000000",
        };
        return $"{B64Url(PyJson.DumpsCompact(header))}.{B64Url(PyJson.DumpsCompact(claims))}.";
    }

    private static string B64Url(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
