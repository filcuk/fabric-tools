namespace FabricTools.Auth;

/// <summary>User-facing authentication failure (short message for the CLI).</summary>
public sealed class AuthException(string message, bool canceled = false, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The user canceled sign-in (shown as a Warning, not an Error).</summary>
    public bool Canceled { get; } = canceled;

    private static readonly string[] CancelMarkers =
    [
        "user canceled",
        "user cancelled",
        "usercanceled",
        "status_usercanceled",
        "authentication_canceled",
        "auth_canceled",
    ];

    internal static bool LooksCanceled(string text)
    {
        var lowered = text.ToLowerInvariant();
        return CancelMarkers.Any(m => lowered.Contains(m, StringComparison.Ordinal));
    }

    /// <summary>Map an Azure Identity failure (including inner exceptions) to a short CLI message.</summary>
    public static AuthException FromException(Exception exc)
    {
        var text = string.Join('\n', Chain(exc).Select(e => e.Message));
        if (LooksCanceled(text))
        {
            return new AuthException("Sign-in was canceled.", canceled: true, exc);
        }

        return new AuthException(
            "Authentication failed. Complete sign-in when prompted, or set AZURE_TENANT_ID, AZURE_CLIENT_ID, and AZURE_CLIENT_SECRET.",
            inner: exc);
    }

    private static IEnumerable<Exception> Chain(Exception exc)
    {
        for (Exception? current = exc; current is not null; current = current.InnerException)
        {
            yield return current;
            if (current is AggregateException aggregate)
            {
                foreach (var nested in aggregate.InnerExceptions.SelectMany(Chain))
                {
                    yield return nested;
                }
            }
        }
    }

    /// <summary>First line of an error, capped at 200 characters.</summary>
    internal static string ShortErrorText(Exception exc)
    {
        var text = exc.Message.Trim();
        if (text.Length == 0)
        {
            text = exc.GetType().Name;
        }

        var first = text.Split('\n')[0].Trim();
        return first.Length > 200 ? first[..197] + "..." : first;
    }
}
