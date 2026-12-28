using System.Text.Json.Nodes;
using Azure.Core;
using FabricTools.Auth;
using FabricTools.Cli;
using FabricTools.Clients;
using FabricTools.Ui;
using Spectre.Console.Testing;
using static FabricTools.Tests.MockHttp;

namespace FabricTools.Tests;

/// <summary><c>FABRIC_TOOLS_ENDPOINT</c> local emulator override (mirrors <c>tests/test_endpoint.py</c>).</summary>
[Collection(SerialConsoleTests.Name)]
public class EndpointTests
{
    private const string Ep = "http://127.0.0.1:5080";
    private const string Ws = "10000000-0000-4000-8000-000000000001";

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        return name => map.GetValueOrDefault(name);
    }

    private static readonly Func<string, string?> Override = Env((ServiceEndpoints.EndpointEnv, Ep));

    [Fact]
    public void Resolve_MatchesPythonFixtures()
    {
        var fixture = Golden.Load("endpoint/cases.json");
        var workspaceId = fixture["workspaceId"]!.GetValue<string>();
        var failures = new List<string>();
        foreach (var node in fixture["cases"]!.AsArray())
        {
            var c = node!.AsObject();
            var env = c["env"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.Ordinal);
            string expected;
            string actual;
            if (c["error"] is { } error)
            {
                expected = error.GetValue<string>();
                try
                {
                    ServiceEndpoints.Resolve(env.GetValueOrDefault);
                    actual = "<no error>";
                }
                catch (EndpointException exc)
                {
                    actual = exc.Message;
                }
            }
            else
            {
                var endpoints = ServiceEndpoints.Resolve(env.GetValueOrDefault);
                expected = new JsonArray(
                    c["endpoint"]?.DeepClone(),
                    c["fabric"]!.GetValue<string>() == "<default>" ? FabricClient.DefaultBaseUrl : c["fabric"]!.DeepClone(),
                    c["powerBi"]!.GetValue<string>() == "<default>" ? PowerBiClient.DefaultBaseUrl : c["powerBi"]!.DeepClone(),
                    c["xmla"]?.DeepClone(),
                    c["confirmNote"]?.DeepClone(),
                    c["token"]?.DeepClone()).ToJsonString();
                actual = new JsonArray(
                    endpoints.Override,
                    endpoints.FabricBaseUrl,
                    endpoints.PowerBiBaseUrl,
                    endpoints.XmlaDataSource(workspaceId),
                    endpoints.ConfirmNote,
                    endpoints.Token).ToJsonString();
            }

            if (expected != actual)
            {
                failures.Add($"{c["env"]!.ToJsonString()}\n  expected: {expected}\n  actual:   {actual}");
            }
        }

        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    [Fact]
    public void SuppliedToken_IsUsedOnlyWithEndpoint()
    {
        Assert.Equal("mine", ServiceEndpoints.Resolve(Env((ServiceEndpoints.EndpointEnv, Ep), (ServiceEndpoints.TokenEnv, "mine"))).Token);
        Assert.Throws<EndpointException>(() => ServiceEndpoints.Resolve(Env((ServiceEndpoints.TokenEnv, "mine"))));
        Assert.Null(ServiceEndpoints.TryResolve(Env((ServiceEndpoints.EndpointEnv, "http://example.com"))));
    }

    [Fact]
    public void Override_CreatesNoAzureCredentialAndIgnoresServicePrincipal()
    {
        var env = Env(
            (ServiceEndpoints.EndpointEnv, Ep),
            ("AZURE_TENANT_ID", "t"),
            ("AZURE_CLIENT_ID", "c"),
            ("AZURE_CLIENT_SECRET", "s"));

        // Settings that would build a Windows chain: the override must return before touching them.
        var credential = AuthChain.CreateCredential(new AuthChainSettings { IsWindows = true, Record = null }, env);

        var local = Assert.IsType<LocalEndpointCredential>(credential);
        var token = TokenProviders.GetAccessToken(local, AuthScopes.PowerBi);
        Assert.Equal(ServiceEndpoints.Resolve(env).Token, token.Token);
        Assert.False(TokenProviders.ServicePrincipalConfigured(env));
    }

    [Fact]
    public void Override_SendsRequestsOnlyToLoopbackWithFakeToken()
    {
        var endpoints = ServiceEndpoints.Resolve(Override);
        var http = new MockHttp(r => r.Path switch
        {
            var p when p.EndsWith("/jobs/applyChanges/instances", StringComparison.Ordinal) =>
                Respond(202, null, ("Location", $"{Ep}/v1/workspaces/{Ws}/items/df/jobs/instances/j1"), ("Retry-After", "1")),
            var p when p.EndsWith("/jobs/instances/j1", StringComparison.Ordinal) => Respond(200, new JsonObject { ["status"] = "Completed" }),
            _ => Respond(200, new JsonObject { ["id"] = Ws, ["displayName"] = "Dev", ["value"] = new JsonArray() }),
        });

        using (var fabric = new FabricClient(handler: http, sleep: http.Sleep, endpoints: endpoints))
        {
            Assert.Equal($"{Ep}/v1", fabric.BaseUrl);
            fabric.GetWorkspace(Ws);
            fabric.ListItems(Ws);
            fabric.RunDataflowApplyChanges(Ws, "df");
        }

        using (var powerBi = new PowerBiClient(handler: http, sleep: http.Sleep, endpoints: endpoints))
        {
            Assert.Equal($"{Ep}/v1.0/myorg", powerBi.BaseUrl);
            powerBi.GetGroup(Ws);
        }

        Assert.NotEmpty(http.Requests);
        Assert.All(http.Requests, r =>
        {
            Assert.Equal("127.0.0.1", r.Uri.Host);
            Assert.Equal($"Bearer {endpoints.Token}", r.Authorization);
        });
    }

    [Fact]
    public void ExplicitBaseUrlAndToken_Win()
    {
        var http = new MockHttp(_ => Respond(200, new JsonObject { ["id"] = Ws }));
        using var client = new FabricClient(() => "real", "http://127.0.0.1:9/v1/", http, endpoints: ServiceEndpoints.Resolve(Override));
        Assert.Equal("http://127.0.0.1:9/v1", client.BaseUrl);
        client.GetWorkspace(Ws);
        Assert.Equal("Bearer real", http.Requests[0].Authorization);
    }

    [Fact]
    public void Cli_InvalidOverrideIsUserErrorBeforeAnyCommandRuns()
    {
        var output = new StringWriter();
        var code = CliApp.Invoke(["debug", "color"], output, output, Env((ServiceEndpoints.EndpointEnv, "http://example.com")));
        Assert.Equal(ExitCodes.User, code);
        var text = output.ToString();
        Assert.Contains("loopback", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_BareRootAndValidOverrideAreNotBlocked()
    {
        var output = new StringWriter();
        Assert.Equal(ExitCodes.Ok, CliApp.Invoke([], output, output, Env((ServiceEndpoints.EndpointEnv, "http://example.com"))));
        Assert.Equal(ExitCodes.Ok, CliApp.Invoke(["--version"], output, output, Override));
    }

    [Theory]
    [InlineData(null, "default")]
    [InlineData(Ep, Ep)]
    [InlineData("http://example.com", "invalid")]
    public void EnvReport_ShowsEndpointInEffectiveLine(string? endpoint, string shown)
    {
        var console = new TestConsole();
        console.Profile.Width = 250;
        var env = endpoint is null
            ? Env()
            : Env((ServiceEndpoints.EndpointEnv, endpoint), (ServiceEndpoints.TokenEnv, "secret-value"));
        EnvInfo.PrintReport(servicePrincipalConfigured: false, console, env);
        Assert.EndsWith($"; endpoint={shown}", console.Lines[^1].TrimEnd(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", console.Output, StringComparison.Ordinal);
        Assert.Contains(console.Lines, l => l.StartsWith(ServiceEndpoints.EndpointEnv, StringComparison.Ordinal));
    }

    [Fact]
    public void ConfirmOrAbort_NamesOverrideOnRemotePromptsOnly()
    {
        using (var scope = new ConsoleScope("y\n"))
        {
            Prompts.ConfirmOrAbort("Delete X?", silent: false, getEnv: Override);
            Assert.StartsWith($"Local endpoint {Ep} (FABRIC_TOOLS_ENDPOINT); no Azure sign-in.\nDelete X? [y/N]: ", scope.Out.Output.Replace("\r", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        }

        using (var scope = new ConsoleScope("y\n"))
        {
            Prompts.ConfirmOrAbort("Delete local manifest?", silent: false, remote: false, getEnv: Override);
            Assert.StartsWith("Delete local manifest? [y/N]: ", scope.Out.Output, StringComparison.Ordinal);
        }

        using (var scope = new ConsoleScope("y\n"))
        {
            Prompts.ConfirmOrAbort("Delete X?", silent: false, getEnv: Env());
            Assert.StartsWith("Delete X? [y/N]: ", scope.Out.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LocalEndpointCredential_NeverExpiresDuringRun()
    {
        var token = new LocalEndpointCredential("x").GetToken(new TokenRequestContext([AuthScopes.Fabric]), CancellationToken.None);
        Assert.Equal("x", token.Token);
        Assert.True(token.ExpiresOn > DateTimeOffset.UtcNow.AddYears(10));
    }
}
