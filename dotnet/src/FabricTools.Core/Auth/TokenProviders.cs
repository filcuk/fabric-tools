using Azure.Core;
using Azure.Identity;
using FabricTools.Clients;

namespace FabricTools.Auth;

/// <summary>Zero-argument bearer token source used by the REST clients.</summary>
public delegate string TokenProvider();

/// <summary>Token acquisition with short CLI errors (mirrors <c>auth.get_access_token</c> / <c>token_provider</c>).</summary>
public static class TokenProviders
{
    /// <summary>Refresh this long before expiry so a token never lapses mid-request.</summary>
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(5);

    /// <summary>Acquire a token for <paramref name="scope"/>; Azure Identity failures become <see cref="AuthException"/>.</summary>
    public static AccessToken GetAccessToken(TokenCredential credential, string scope = AuthScopes.Fabric)
    {
        try
        {
            return credential.GetToken(new TokenRequestContext([scope]), CancellationToken.None);
        }
        catch (Exception exc) when (exc is AuthenticationFailedException or CredentialUnavailableException)
        {
            throw AuthException.FromException(exc);
        }
    }

    /// <summary>
    /// Provider for <paramref name="scope"/> that reuses the token in-process until shortly before expiry
    /// (avoids walking the credential chain, including silent WAM, on every HTTP request).
    /// </summary>
    public static TokenProvider For(TokenCredential? credential = null, string scope = AuthScopes.Fabric, Func<DateTimeOffset>? now = null)
    {
        var cred = credential ?? AuthChain.CreateCredential();
        now ??= () => DateTimeOffset.UtcNow;
        AccessToken? cached = null;
        var gate = new Lock();
        return () =>
        {
            lock (gate)
            {
                if (cached is not { } token || token.ExpiresOn - ExpiryMargin <= now())
                {
                    cached = GetAccessToken(cred, scope);
                }

                return cached.Value.Token;
            }
        };
    }

    /// <summary>True when service principal env vars are all present (ignored under <c>FABRIC_TOOLS_ENDPOINT</c>).</summary>
    public static bool ServicePrincipalConfigured(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        if (ServiceEndpoints.TryResolve(getEnv)?.IsOverridden == true)
        {
            return false;
        }

        return ServicePrincipalEnv.All(n => !string.IsNullOrEmpty(getEnv(n)));
    }

    private static readonly string[] ServicePrincipalEnv = ["AZURE_TENANT_ID", "AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET"];
}
