using Azure.Identity;

namespace FabricTools.Auth;

/// <summary>
/// Persisted <see cref="AuthenticationRecord"/> for silent re-auth across runs. Same path and JSON
/// as the Python CLI (<c>%LOCALAPPDATA%\fabric-tools\msal-auth-record.json</c>), so existing sign-ins carry over.
/// </summary>
public static class AuthRecordStore
{
    private const string FileName = "msal-auth-record.json";

    /// <summary>Directory for persisted auth state (tokens live in the MSAL cache separately).</summary>
    public static string DataDirectory(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var local = getEnv("LOCALAPPDATA");
            return string.IsNullOrEmpty(local)
                ? Path.Combine(home, "AppData", "Local", "fabric-tools")
                : Path.Combine(local, "fabric-tools");
        }

        var xdg = getEnv("XDG_CONFIG_HOME");
        return string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config", "fabric-tools") : Path.Combine(xdg, "fabric-tools");
    }

    public static string DefaultPath => Path.Combine(DataDirectory(), FileName);

    /// <summary>Load a saved record, or <c>null</c> when missing or invalid.</summary>
    public static AuthenticationRecord? Load(string? path = null)
    {
        try
        {
            using var stream = File.OpenRead(path ?? DefaultPath);
            return AuthenticationRecord.Deserialize(stream);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                        or ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public static void Save(AuthenticationRecord record, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        record.Serialize(stream);
    }
}
