using System.Text;
using Azure.Core;
using Azure.Identity;
using FabricTools.Auth;
using FabricTools.Ui;

namespace FabricTools.Tests;

[Collection(SerialConsoleTests.Name)]
public class AuthTests
{
    private const string RecordJson =
        """{"username":"user@contoso.com","authority":"login.microsoftonline.com","homeAccountId":"oid.tid","tenantId":"tid","clientId":"04b07795-8ddb-461a-bbee-02f9e1bf7b46","version":"1.0"}""";

    private sealed class FakeCredential(Func<TokenRequestContext, AccessToken> get) : TokenCredential
    {
        public int Calls { get; private set; }

        public List<string[]> Scopes { get; } = [];

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            Scopes.Add(requestContext.Scopes);
            return get(requestContext);
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private static AccessToken Token(string value = "tok", DateTimeOffset? expires = null) =>
        new(value, expires ?? DateTimeOffset.UtcNow.AddHours(1));

    private static AuthenticationRecord Record() =>
        AuthenticationRecord.Deserialize(new MemoryStream(Encoding.UTF8.GetBytes(RecordJson)));

    private static TokenRequestContext Context => new(["scope"]);

    [Fact]
    public void AuthRecord_Roundtrip()
    {
        var path = Path.Combine(Path.GetTempPath(), "ft-auth-" + Guid.NewGuid().ToString("N"), "msal-auth-record.json");
        try
        {
            AuthRecordStore.Save(Record(), path);
            var loaded = AuthRecordStore.Load(path);
            Assert.NotNull(loaded);
            Assert.Equal("user@contoso.com", loaded.Username);
            Assert.Equal("tid", loaded.TenantId);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void AuthRecord_ReadsPythonFormat()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, RecordJson);
            Assert.Equal("oid.tid", AuthRecordStore.Load(path)?.HomeAccountId);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AuthRecord_MissingOrInvalidIsNull()
    {
        Assert.Null(AuthRecordStore.Load(Path.Combine(Path.GetTempPath(), "ft-missing-" + Guid.NewGuid().ToString("N"))));
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "not json");
            Assert.Null(AuthRecordStore.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AuthRecord_DataDirectoryUsesLocalAppData()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(Path.Combine(@"C:\Local", "fabric-tools"), AuthRecordStore.DataDirectory(n => n == "LOCALAPPDATA" ? @"C:\Local" : null));
    }

    [Fact]
    public void Persisting_AuthenticatesOnceAndSavesRecord()
    {
        var inner = new FakeCredential(_ => Token());
        var authenticated = 0;
        var saved = new List<AuthenticationRecord>();
        var wrapped = new PersistingAuthRecordCredential(
            inner,
            (_, _) =>
            {
                authenticated++;
                return Record();
            },
            hasRecord: false,
            saved.Add);

        Assert.Equal("tok", wrapped.GetToken(Context, default).Token);
        Assert.Equal("tok", wrapped.GetToken(Context, default).Token);
        Assert.Equal(1, authenticated);
        Assert.Single(saved);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public void Persisting_WithExistingRecordNeverAuthenticates()
    {
        var wrapped = new PersistingAuthRecordCredential(
            new FakeCredential(_ => Token()),
            (_, _) => throw new InvalidOperationException("should not prompt"),
            hasRecord: true);
        Assert.Equal("tok", wrapped.GetToken(Context, default).Token);
    }

    [Fact]
    public void TokenProvider_UsesRequestedScope_AndCachesUntilNearExpiry()
    {
        var now = DateTimeOffset.UtcNow;
        var inner = new FakeCredential(_ => Token("t" + now.Ticks, now.AddMinutes(30)));
        var provider = TokenProviders.For(inner, AuthScopes.PowerBi, () => now);

        Assert.StartsWith("t", provider(), StringComparison.Ordinal);
        provider();
        Assert.Equal(1, inner.Calls);
        Assert.Equal([AuthScopes.PowerBi], inner.Scopes[0]);

        now = now.AddMinutes(26);
        provider();
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public void TokenProvider_DefaultsToFabricScope()
    {
        var inner = new FakeCredential(_ => Token());
        TokenProviders.For(inner)();
        Assert.Equal([AuthScopes.Fabric], inner.Scopes[0]);
    }

    private static AuthChainSettings Settings(bool windows = true, bool unreliable = false) =>
        new() { IsWindows = windows, InteractiveBrokerUnreliable = unreliable, Record = null };

    [Fact]
    public void Chain_OnConsole_HasAllMethodsInOrder()
    {
        var steps = AuthChain.BuildSteps(Settings());
        Assert.Equal(["environment", "windows-account", "windows", "browser", "device-code"], steps.Select(s => s.Label));
        Assert.IsType<EnvironmentCredential>(steps[0].Credential);
    }

    [Fact]
    public void Chain_InIde_SkipsInteractiveBroker()
    {
        Assert.Equal(["environment", "windows-account", "browser", "device-code"], AuthChain.BuildSteps(Settings(unreliable: true)).Select(s => s.Label));
    }

    [Fact]
    public void Chain_OffWindows_SkipsBroker()
    {
        Assert.Equal(["environment", "browser", "device-code"], AuthChain.BuildSteps(Settings(windows: false)).Select(s => s.Label));
    }

    [Fact]
    public void Chain_BrokerStepsAreTimed()
    {
        var steps = AuthChain.BuildSteps(Settings()).ToDictionary(s => s.Label, s => s.Credential);
        static TimedCredential Timed(TokenCredential c) =>
            (TimedCredential)((ChainContinueCredential)((AnnouncingCredential)c).Inner).Inner;

        Assert.Equal(TimeSpan.FromSeconds(10), Timed(steps["windows-account"]).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(45), Timed(steps["windows"]).Timeout);
        Assert.Equal("auth: authenticating (browser)…", ((AnnouncingCredential)steps["browser"]).Message);
    }

    [Fact]
    public void Timed_ReturnsToken()
    {
        var timed = new TimedCredential(new FakeCredential(_ => Token()), TimeSpan.FromSeconds(5), "x");
        Assert.Equal("tok", timed.GetToken(Context, default).Token);
    }

    [Fact]
    public void Timed_PropagatesError()
    {
        var timed = new TimedCredential(new FakeCredential(_ => throw new InvalidOperationException("boom")), TimeSpan.FromSeconds(5), "x");
        Assert.Equal("boom", Assert.Throws<InvalidOperationException>(() => timed.GetToken(Context, default)).Message);
    }

    [Fact]
    public void Timed_TimesOut()
    {
        using var gate = new ManualResetEventSlim();
        var timed = new TimedCredential(
            new FakeCredential(_ =>
            {
                gate.Wait(TimeSpan.FromSeconds(5));
                return Token();
            }),
            TimeSpan.FromMilliseconds(50),
            "Windows sign-in prompt");
        var exc = Assert.Throws<CredentialUnavailableException>(() => timed.GetToken(Context, default));
        Assert.Equal("Windows sign-in prompt did not complete within 0 seconds; trying another sign-in method.", exc.Message);
        gate.Set();
    }

    [Fact]
    public void ChainContinue_ConvertsHardFailures()
    {
        var wrapped = new ChainContinueCredential(new FakeCredential(_ => throw new AuthenticationFailedException("user canceled\nmore detail")));
        var exc = Assert.Throws<CredentialUnavailableException>(() => wrapped.GetToken(Context, default));
        Assert.Equal("user canceled", exc.Message);
    }

    [Fact]
    public void ChainContinue_PassesUnavailableThrough()
    {
        var original = new CredentialUnavailableException("nope");
        var wrapped = new ChainContinueCredential(new FakeCredential(_ => throw original));
        Assert.Same(original, Assert.Throws<CredentialUnavailableException>(() => wrapped.GetToken(Context, default)));
    }

    [Fact]
    public void AuthError_FromUserCancel()
    {
        var exc = AuthException.FromException(new AuthenticationFailedException("chain failed", new InvalidOperationException("STATUS_UserCanceled")));
        Assert.True(exc.Canceled);
        Assert.Equal("Sign-in was canceled.", exc.Message);
    }

    [Fact]
    public void AuthError_FromGenericFailure()
    {
        var exc = AuthException.FromException(new AuthenticationFailedException("AADSTS50076 something"));
        Assert.False(exc.Canceled);
        Assert.StartsWith("Authentication failed. Complete sign-in when prompted", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GetAccessToken_RaisesAuthException()
    {
        var cred = new FakeCredential(_ => throw new CredentialUnavailableException("nothing worked"));
        Assert.Throws<AuthException>(() => TokenProviders.GetAccessToken(cred));
    }

    [Theory]
    [InlineData("vscode", null, false, true)]
    [InlineData(null, "1", false, true)]
    [InlineData(null, null, true, true)]
    [InlineData(null, null, false, false)]
    public void BrokerInteractiveUnreliable(string? termProgram, string? injection, bool redirected, bool expected)
    {
        string? Env(string name) => name switch
        {
            "TERM_PROGRAM" => termProgram,
            "VSCODE_INJECTION" => injection,
            _ => null,
        };
        Assert.Equal(expected, AuthChain.BrokerInteractiveUnreliable(Env, redirected));
    }

    [Fact]
    public void Announcing_UpdatesStatusOnce()
    {
        var messages = new List<string>();
        var wrapped = new AnnouncingCredential(new FakeCredential(_ => Token()), "auth: authenticating (browser)…", messages.Add);
        wrapped.GetToken(Context, default);
        wrapped.GetToken(Context, default);
        Assert.Equal(["auth: authenticating (browser)…"], messages);
    }

    [Fact]
    public void Announce_DoesNotOverwriteNonAuthStatus()
    {
        using var scope = new ConsoleScope();
        using (ActivityStatus.Busy("1 of 2 · report: comparing (Sales)…"))
        {
            AnnouncingCredential.Announce(ActivityStatus.StatusDetail("auth", "authenticating", "Windows account"));
            Assert.Equal("1 of 2 · report: comparing (Sales)…", ActivityStatus.CurrentMessage);
        }
    }

    [Fact]
    public void Announce_UpdatesWhenStatusIsAuthenticating()
    {
        using var scope = new ConsoleScope();
        var message = ActivityStatus.StatusDetail("auth", "authenticating", "Windows account");
        using (ActivityStatus.Busy(ActivityStatus.AuthStatusPrefix + "…"))
        {
            AnnouncingCredential.Announce(message);
            Assert.Equal(message, ActivityStatus.CurrentMessage);
        }
    }

    [Fact]
    public void DeviceCodePrompt_PrintsCodeAndAnnounces()
    {
        using var scope = new ConsoleScope();
        var messages = new List<string>();
        AuthChain.DeviceCodePrompt("https://microsoft.com/devicelogin", "ABCD1234", messages.Add);
        Assert.Equal(["auth: authenticating (device code)…"], messages);
        Assert.Equal("To sign in, open https://microsoft.com/devicelogin and enter ABCD1234", scope.Err.Lines[0]);
    }

    [Fact]
    public void DeviceCodePrompt_StaysAboveLiveSpinner()
    {
        using var scope = new ConsoleScope(live: true);
        using (ActivityStatus.Busy("auth: authenticating…"))
        {
            AuthChain.DeviceCodePrompt("https://microsoft.com/devicelogin", "ABCD1234", _ => { });
        }

        Assert.Contains("enter ABCD1234\n", scope.Live!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ServicePrincipalConfigured_RequiresAllThree()
    {
        Assert.True(TokenProviders.ServicePrincipalConfigured(_ => "x"));
        Assert.False(TokenProviders.ServicePrincipalConfigured(n => n == "AZURE_CLIENT_SECRET" ? null : "x"));
    }
}
