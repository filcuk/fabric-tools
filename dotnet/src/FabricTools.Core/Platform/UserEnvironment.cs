using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FabricTools.Platform;

/// <summary>Persistent per-user environment variables (Windows: <c>HKCU\Environment</c>).</summary>
public interface IUserEnvironmentStore
{
    /// <summary>Write <paramref name="name"/>=<paramref name="value"/> for the user.</summary>
    void Write(string name, string value);

    /// <summary>Remove <paramref name="name"/> for the user (no-op when absent).</summary>
    void Delete(string name);
}

/// <summary>Default store: registry on Windows; unsupported elsewhere.</summary>
public static class UserEnvironment
{
    public static IUserEnvironmentStore Default { get; } =
        OperatingSystem.IsWindows() ? new WindowsUserEnvironmentStore() : new UnsupportedUserEnvironmentStore();
}

/// <summary>Thrown when user environment updates are not possible on this platform.</summary>
public sealed class PlatformNotSupportedForEnvException(string message) : Exception(message);

internal sealed class UnsupportedUserEnvironmentStore : IUserEnvironmentStore
{
    private const string Message = "Setting or unsetting user environment variables is only supported on Windows.";

    public void Write(string name, string value) => throw new PlatformNotSupportedForEnvException(Message);

    public void Delete(string name) => throw new PlatformNotSupportedForEnvException(Message);
}

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsUserEnvironmentStore : IUserEnvironmentStore
{
    private const string KeyPath = "Environment";

    public void Write(string name, string value)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(KeyPath))
        {
            key.SetValue(name, value, RegistryValueKind.String);
        }

        BroadcastEnvironmentChange();
    }

    public void Delete(string name)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(KeyPath))
        {
            if (key.GetValue(name) is null)
            {
                return;
            }

            key.DeleteValue(name, throwOnMissingValue: false);
        }

        BroadcastEnvironmentChange();
    }

    /// <summary>Best-effort WM_SETTINGCHANGE; never block the CLI on hung window managers.</summary>
    internal static void BroadcastEnvironmentChange()
    {
        var thread = new Thread(() =>
        {
            try
            {
                _ = SendMessageTimeoutW(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "Environment", 0x0002, 500, out _);
            }
#pragma warning disable CA1031 // Broadcast is best-effort.
            catch (Exception)
            {
            }
#pragma warning restore CA1031
        })
        {
            IsBackground = true,
        };
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(1));
    }

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr SendMessageTimeoutW(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        string lParam,
        uint flags,
        uint timeout,
        out IntPtr result);
}
