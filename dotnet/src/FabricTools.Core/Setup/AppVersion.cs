using System.Reflection;

namespace FabricTools.Setup;

/// <summary>Version of the running build.</summary>
public static class AppVersion
{
    /// <summary>Product version without build metadata (e.g. <c>0.7.0</c>).</summary>
    public static string Current { get; } =
        (typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];
}
