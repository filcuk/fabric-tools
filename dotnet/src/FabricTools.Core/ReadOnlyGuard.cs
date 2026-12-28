using FabricTools.Sync;

namespace FabricTools;

/// <summary>Raised when <c>FABRIC_TOOLS_READONLY</c> blocks a mutating action.</summary>
public sealed class ReadOnlyException(string message) : Exception(message);

/// <summary>Read-only guard for agent-safe sessions (mirrors <c>fabric_tools.readonly</c>).</summary>
/// <remarks><c>--silent</c> never overrides this guard.</remarks>
public static class ReadOnlyGuard
{
    public const string ReadOnlyEnv = "FABRIC_TOOLS_READONLY";

    private const string Hint = "Unset it, or use --dry-run to validate without changes.";

    internal static bool IsTruthy(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

    public static bool IsEnabled(Func<string, string?>? getEnv = null) =>
        IsTruthy((getEnv ?? Environment.GetEnvironmentVariable)(ReadOnlyEnv));

    /// <summary>Refuse deploy/delete execute; <c>--dry-run</c>, download and compare are always allowed.</summary>
    public static void EnsureCommandAllowed(CommandMode mode, bool dryRun, Func<string, string?>? getEnv = null)
    {
        if (dryRun || !mode.IsMutating() || !IsEnabled(getEnv))
        {
            return;
        }

        throw new ReadOnlyException($"Refusing {mode.ToWord()}: {ReadOnlyEnv} is set. {Hint}");
    }

    /// <summary>Refuse a named mutating action outside <see cref="CommandMode"/> (e.g. role member add).</summary>
    public static void EnsureMutationAllowed(string action, bool dryRun, Func<string, string?>? getEnv = null)
    {
        if (dryRun || !IsEnabled(getEnv))
        {
            return;
        }

        throw new ReadOnlyException($"Refusing {action}: {ReadOnlyEnv} is set. {Hint}");
    }

    /// <summary>Refuse mutating setup actions (install / update / uninstall / clean).</summary>
    public static void EnsureSetupMutationAllowed(string action, Func<string, string?>? getEnv = null)
    {
        if (!IsEnabled(getEnv))
        {
            return;
        }

        throw new ReadOnlyException(
            $"Refusing setup {action}: {ReadOnlyEnv} is set. "
            + "Unset it to allow install, update, uninstall, or clean "
            + "(setup status and setup update --check remain allowed).");
    }
}
