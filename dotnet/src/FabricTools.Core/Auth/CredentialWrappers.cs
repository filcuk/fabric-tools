using Azure.Core;
using Azure.Identity;
using FabricTools.Ui;

namespace FabricTools.Auth;

/// <summary>Base for synchronous decorators; async calls delegate to the sync path (the CLI is sequential).</summary>
internal abstract class SyncCredential : TokenCredential
{
    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        ValueTask.FromResult(GetToken(requestContext, cancellationToken));
}

/// <summary>Update the auth spinner before the first token attempt (mirrors <c>_AnnouncingCredential</c>).</summary>
internal sealed class AnnouncingCredential(TokenCredential inner, string message, Action<string>? announce = null) : SyncCredential
{
    private bool _announced;

    public TokenCredential Inner => inner;

    public string Message => message;

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        if (!_announced)
        {
            (announce ?? Announce)(message);
            _announced = true;
        }

        return inner.GetToken(requestContext, cancellationToken);
    }

    /// <summary>Show auth progress without overwriting download/deploy/compare progress during later refreshes.</summary>
    internal static void Announce(string message)
    {
        var active = ActivityStatus.CurrentMessage;
        if (active is not null && !active.StartsWith(ActivityStatus.AuthStatusPrefix, StringComparison.Ordinal))
        {
            return;
        }

        ActivityStatus.Update(message);
    }
}

/// <summary>
/// Turn hard failures (including user cancel) into <see cref="CredentialUnavailableException"/> so
/// <see cref="ChainedTokenCredential"/> continues to the next sign-in method.
/// </summary>
internal sealed class ChainContinueCredential(TokenCredential inner) : SyncCredential
{
    public TokenCredential Inner => inner;

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        try
        {
            return inner.GetToken(requestContext, cancellationToken);
        }
        catch (CredentialUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Must not break the credential chain.
        catch (Exception exc)
#pragma warning restore CA1031
        {
            throw new CredentialUnavailableException(AuthException.ShortErrorText(exc), exc);
        }
    }
}

/// <summary>Fail a hanging token call (e.g. WAM in an IDE terminal) so the chain can try the next method.</summary>
internal sealed class TimedCredential(TokenCredential inner, TimeSpan timeout, string label) : SyncCredential
{
    public TokenCredential Inner => inner;

    public TimeSpan Timeout => timeout;

    public string Label => label;

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        var task = Task.Run(() => inner.GetToken(requestContext, cancellationToken), cancellationToken);
        bool completed;
        try
        {
            completed = task.Wait(timeout, cancellationToken);
        }
        catch (AggregateException aggregate) when (aggregate.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(aggregate.InnerExceptions[0]).Throw();
            throw;
        }

        if (!completed)
        {
            // The abandoned call keeps running on a pool thread; its result is ignored.
            throw new CredentialUnavailableException(
                $"{label} did not complete within {(int)timeout.TotalSeconds} seconds; trying another sign-in method.");
        }

        return task.Result;
    }
}

/// <summary>
/// Save the <see cref="AuthenticationRecord"/> so later runs sign in silently. When no record exists yet,
/// calls <c>Authenticate</c> once (the only interactive prompt), then gets the token silently from the
/// cache — unlike the Python wrapper, which authenticated again after <c>get_token</c>.
/// </summary>
internal sealed class PersistingAuthRecordCredential(
    TokenCredential inner,
    Func<TokenRequestContext, CancellationToken, AuthenticationRecord> authenticate,
    bool hasRecord,
    Action<AuthenticationRecord>? save = null) : SyncCredential
{
    private bool _recordSaved = hasRecord;

    public TokenCredential Inner => inner;

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        if (!_recordSaved)
        {
            var record = authenticate(requestContext, cancellationToken);
            _recordSaved = true;
            try
            {
                (save ?? (r => AuthRecordStore.Save(r)))(record);
            }
            catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
            {
                // Persistence must not break API calls.
            }
        }

        return inner.GetToken(requestContext, cancellationToken);
    }
}
