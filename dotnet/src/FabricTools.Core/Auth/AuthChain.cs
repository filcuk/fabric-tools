using System.Runtime.InteropServices;
using Azure.Core;
using Azure.Identity;
using Azure.Identity.Broker;
using FabricTools.Clients;
using FabricTools.Ui;

namespace FabricTools.Auth;

/// <summary>API scopes used by fabric-tools.</summary>
public static class AuthScopes
{
    public const string Fabric = "https://api.fabric.microsoft.com/.default";
    public const string PowerBi = "https://analysis.windows.net/powerbi/api/.default";
}

/// <summary>Inputs that shape the credential chain (overridable for tests).</summary>
public sealed record AuthChainSettings
{
    public bool IsWindows { get; init; } = OperatingSystem.IsWindows();

    /// <summary>WAM account picker is unlikely to appear (IDE / non-TTY), so skip interactive WAM.</summary>
    public bool InteractiveBrokerUnreliable { get; init; } = AuthChain.BrokerInteractiveUnreliable();

    public AuthenticationRecord? Record { get; init; } = AuthRecordStore.Load();

    public static AuthChainSettings Detect() => new();
}

/// <summary>One sign-in method in the chain.</summary>
public sealed record AuthStep(string Label, TokenCredential Credential);

/// <summary>
/// Credential chain (mirrors <c>auth.create_credential</c>): service principal env vars → silent WAM
/// (10s cap) → interactive WAM (45s cap; skipped in IDE / non-TTY) → browser → device code. Interactive
/// methods share the persistent MSAL cache <c>fabric-tools</c> and the saved authentication record; hard
/// failures (including cancel) continue to the next method.
/// </summary>
public static partial class AuthChain
{
    private const string CacheName = "fabric-tools";
    internal static readonly TimeSpan SilentBrokerTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan InteractiveBrokerTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Build the chain, or under <c>FABRIC_TOOLS_ENDPOINT</c> a <see cref="LocalEndpointCredential"/> with the fake
    /// token (no Azure credential, cache or auth record is touched).
    /// </summary>
    public static TokenCredential CreateCredential(AuthChainSettings? settings = null, Func<string, string?>? getEnv = null)
    {
        if (ServiceEndpoints.Resolve(getEnv).Token is { } fake)
        {
            return new LocalEndpointCredential(fake);
        }

        return new ChainedTokenCredential([.. BuildSteps(settings ?? AuthChainSettings.Detect()).Select(s => s.Credential)]);
    }

    public static IReadOnlyList<AuthStep> BuildSteps(AuthChainSettings settings)
    {
        var steps = new List<AuthStep> { new("environment", new EnvironmentCredential()) };

        if (settings.IsWindows)
        {
            var silent = BrokerCredential(settings.Record, interactive: false);
            steps.Add(new(
                "windows-account",
                new AnnouncingCredential(
                    new ChainContinueCredential(new TimedCredential(silent, SilentBrokerTimeout, "Windows account sign-in")),
                    ActivityStatus.StatusDetail("auth", "authenticating", "Windows account"))));

            if (!settings.InteractiveBrokerUnreliable)
            {
                var interactive = BrokerCredential(settings.Record, interactive: true);
                steps.Add(new(
                    "windows",
                    new AnnouncingCredential(
                        new ChainContinueCredential(new TimedCredential(
                            Persisting(interactive, interactive.Authenticate, settings.Record),
                            InteractiveBrokerTimeout,
                            "Windows sign-in prompt")),
                        ActivityStatus.StatusDetail("auth", "authenticating", "Windows"))));
            }
        }

        var browser = new InteractiveBrowserCredential(UserOptions(new InteractiveBrowserCredentialOptions(), settings.Record));
        steps.Add(new(
            "browser",
            new AnnouncingCredential(
                new ChainContinueCredential(Persisting(browser, browser.Authenticate, settings.Record)),
                ActivityStatus.StatusDetail("auth", "authenticating", "browser"))));

        var deviceOptions = UserOptions(new DeviceCodeCredentialOptions(), settings.Record);
        deviceOptions.DeviceCodeCallback = (info, _) =>
        {
            DeviceCodePrompt(info.VerificationUri.ToString(), info.UserCode);
            return Task.CompletedTask;
        };
        var device = new DeviceCodeCredential(deviceOptions);
        steps.Add(new(
            "device-code",
            new AnnouncingCredential(
                new ChainContinueCredential(Persisting(device, device.Authenticate, settings.Record)),
                ActivityStatus.StatusDetail("auth", "authenticating", "device code"))));

        return steps;
    }

    /// <summary>Stable stderr line (not spinner text) so the code survives status updates.</summary>
    internal static void DeviceCodePrompt(string verificationUri, string userCode, Action<string>? announce = null)
    {
        ActivityStatus.WriteLine($"To sign in, open {verificationUri} and enter {userCode}");
        (announce ?? AnnouncingCredential.Announce)(ActivityStatus.StatusDetail("auth", "authenticating", "device code"));
    }

    /// <summary>True when a WAM account picker is unlikely to appear (VS Code terminal, or stderr not a TTY).</summary>
    public static bool BrokerInteractiveUnreliable(Func<string, string?>? getEnv = null, bool? stderrRedirected = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        if (string.Equals(getEnv("TERM_PROGRAM"), "vscode", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(getEnv("VSCODE_INJECTION")))
        {
            return true;
        }

        return stderrRedirected ?? Console.IsErrorRedirected;
    }

    private static PersistingAuthRecordCredential Persisting(
        TokenCredential credential,
        Func<TokenRequestContext, CancellationToken, AuthenticationRecord> authenticate,
        AuthenticationRecord? record) =>
        new(credential, authenticate, hasRecord: record is not null);

    private static InteractiveBrowserCredential BrokerCredential(AuthenticationRecord? record, bool interactive)
    {
        var options = UserOptions(new InteractiveBrowserCredentialBrokerOptions(ConsoleParentWindow()), record);
        options.UseDefaultBrokerAccount = true;
        options.DisableAutomaticAuthentication = !interactive;
        return new InteractiveBrowserCredential(options);
    }

    private static T UserOptions<T>(T options, AuthenticationRecord? record)
        where T : TokenCredentialOptions
    {
        switch (options)
        {
            case InteractiveBrowserCredentialOptions browser:
                browser.AdditionallyAllowedTenants.Add("*");
                browser.TokenCachePersistenceOptions = new TokenCachePersistenceOptions { Name = CacheName };
                browser.AuthenticationRecord = record;
                break;
            case DeviceCodeCredentialOptions device:
                device.AdditionallyAllowedTenants.Add("*");
                device.TokenCachePersistenceOptions = new TokenCachePersistenceOptions { Name = CacheName };
                device.AuthenticationRecord = record;
                break;
        }

        return options;
    }

    /// <summary>Parent window for the WAM picker: the console's root owner (works under Windows Terminal).</summary>
    private static IntPtr ConsoleParentWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        var console = GetConsoleWindow();
        if (console == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var owner = GetAncestor(console, 3 /* GA_ROOTOWNER */);
        return owner == IntPtr.Zero ? console : owner;
    }

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetConsoleWindow();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetAncestor(IntPtr hwnd, uint flags);
}
