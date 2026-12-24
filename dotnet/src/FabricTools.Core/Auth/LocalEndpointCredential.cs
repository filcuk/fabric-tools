using Azure.Core;

namespace FabricTools.Auth;

/// <summary>Fake credential used under <c>FABRIC_TOOLS_ENDPOINT</c>; never contacts Azure.</summary>
public sealed class LocalEndpointCredential(string token) : TokenCredential
{
    private static readonly DateTimeOffset Expiry = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        new(token, Expiry);

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        new(GetToken(requestContext, cancellationToken));
}
