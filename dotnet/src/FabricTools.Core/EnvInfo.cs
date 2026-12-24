using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Platform;
using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools;

/// <summary>Kind of a catalogued env var: flag (truthy), plain value, or secret (never printed).</summary>
public enum EnvKind
{
    Flag,
    Value,
    Secret,
}

/// <summary>Invalid env name or user-environment update failure.</summary>
public sealed class EnvException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>One supported environment variable.</summary>
public sealed record EnvVarSpec(string Name, string Description, EnvKind Kind);

/// <summary>Resolved display fields for one env var in the current process.</summary>
public sealed record EnvVarStatus(string Name, string Value, string Status, string Description, EnvKind Kind);

/// <summary>Catalog, report and user-environment set/unset (mirrors <c>fabric_tools.env_info</c>).</summary>
public static class EnvInfo
{
    public const string DisableUpdateCheckEnv = "FABRIC_TOOLS_DISABLE_UPDATE_CHECK";

    private const string ColumnGap = "  ";
    private static readonly string[] Headers = ["NAME", "VALUE", "STATUS", "DESCRIPTION"];

    private const string NewTerminalHint =
        "Open a new terminal (restart your IDE if needed) for other apps/shells to see the change.";

    /// <summary>Keep in sync with README / AGENTS; used by <c>fabric-tools env list</c>.</summary>
    public static readonly IReadOnlyList<EnvVarSpec> Specs =
    [
        new(ReadOnlyGuard.ReadOnlyEnv, "Refuse deploy/delete execute and mutating setup (install / update / uninstall).", EnvKind.Flag),
        new(DisableUpdateCheckEnv, "Disable once-per-day background update notice.", EnvKind.Flag),
        new(
            DisplayFormat.GuidLengthEnv,
            $"GUID prefix length in messages (default {DisplayFormat.DefaultGuidLength}; full for whole GUIDs).",
            EnvKind.Value),
        new("FABRIC_TOOLS_XMLA_SCRIPT", "Override path to xmla_role_members.ps1 (RLS role membership).", EnvKind.Value),
        new("FABRIC_TOOLS_XMLA_TIMEOUT", "XMLA role-operation timeout in seconds (default 25).", EnvKind.Value),
        new("FABRIC_TOOLS_XMLA_CONNECT_TIMEOUT", "XMLA connect timeout in seconds (default 15; capped by overall timeout).", EnvKind.Value),
        new(
            ServiceEndpoints.EndpointEnv,
            "Local emulator base URL (loopback only); redirects Fabric, Power BI and XMLA and skips Azure sign-in.",
            EnvKind.Value),
        new(ServiceEndpoints.TokenEnv, $"Fake bearer token sent with {ServiceEndpoints.EndpointEnv} (value never printed).", EnvKind.Secret),
        new("AZURE_TENANT_ID", "Service principal tenant (with CLIENT_ID and CLIENT_SECRET).", EnvKind.Value),
        new("AZURE_CLIENT_ID", "Service principal application (client) id.", EnvKind.Value),
        new("AZURE_CLIENT_SECRET", "Service principal secret (value never printed).", EnvKind.Secret),
    ];

    public static EnvVarSpec GetSpec(string name) =>
        Specs.FirstOrDefault(s => s.Name == name)
        ?? throw new EnvException($"Unknown environment variable '{name}'. Supported: {string.Join(", ", Specs.Select(s => s.Name))}");

    public static IReadOnlyList<EnvVarStatus> CollectStatuses(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        return [.. Specs.Select(spec => Resolve(spec, getEnv(spec.Name)))];
    }

    private static EnvVarStatus Resolve(EnvVarSpec spec, string? raw)
    {
        var present = !string.IsNullOrEmpty(raw);
        var (value, status) = spec.Kind switch
        {
            EnvKind.Flag when !present => ("(unset)", "unset"),
            EnvKind.Flag => (raw!, ReadOnlyGuard.IsTruthy(raw) ? "enabled" : "set (not enabled)"),
            EnvKind.Secret => (present ? "***" : "(unset)", present ? "set" : "unset"),
            _ => (present ? raw! : "(unset)", present ? "set" : "unset"),
        };
        return new EnvVarStatus(spec.Name, value, status, spec.Description, spec.Kind);
    }

    private static string[] Cells(EnvVarStatus row) => [row.Name, row.Value, row.Status, row.Description];

    private static int[] ColumnWidths(IEnumerable<string[]> rows)
    {
        var widths = Headers.Select(h => h.Length).ToArray();
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Length; i++)
            {
                widths[i] = Math.Max(widths[i], row[i].Length);
            }
        }

        return widths;
    }

    /// <summary>Plain aligned table (header + rows); used by tests.</summary>
    public static string FormatTable(IReadOnlyList<EnvVarStatus> rows)
    {
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var cells = rows.Select(Cells).ToList();
        var widths = ColumnWidths(cells);
        var lines = new[] { Headers }.Concat(cells)
            .Select(row => string.Join(ColumnGap, row.Select((cell, i) => cell.PadRight(widths[i]))));
        return string.Join('\n', lines);
    }

    /// <summary>Print the env table (blue headers, coloured status, dim description), then Effective.</summary>
    public static void PrintReport(bool servicePrincipalConfigured, IAnsiConsole? console = null, Func<string, string?>? getEnv = null)
    {
        console ??= Consoles.Out;
        var rows = CollectStatuses(getEnv);
        var widths = ColumnWidths(rows.Select(Cells));

        for (var i = 0; i < Headers.Length; i++)
        {
            console.Write(new Text((i > 0 ? ColumnGap : string.Empty)));
            console.Write(new Text(Headers[i].PadRight(widths[i]), Palette.Header));
        }

        console.WriteLine();
        foreach (var row in rows)
        {
            var cells = Cells(row);
            for (var i = 0; i < cells.Length; i++)
            {
                var style = i switch
                {
                    2 => Palette.EnvStatusStyle(row.Status),
                    3 => Palette.Dim,
                    _ => Style.Plain,
                };
                console.Write(new Text(i > 0 ? ColumnGap : string.Empty));
                console.Write(new Text(cells[i].PadRight(widths[i]), style));
            }

            console.WriteLine();
        }

        var readOnly = ReadOnlyGuard.IsEnabled(getEnv);
        console.WriteLine();
        console.Write(new Text("Effective: read-only="));
        console.Write(new Text(readOnly ? "on" : "off", readOnly ? Palette.Ok : Palette.Dim));
        console.Write(new Text("; service principal="));
        console.Write(new Text(
            servicePrincipalConfigured ? "configured" : "not configured",
            servicePrincipalConfigured ? Palette.Ok : Palette.Dim));
        console.Write(new Text("; endpoint="));
        if (ServiceEndpoints.TryResolve(getEnv) is not { } endpoints)
        {
            console.Write(new Text("invalid", Palette.Warn));
        }
        else
        {
            console.Write(new Text(endpoints.Override ?? "default", endpoints.IsOverridden ? Palette.Ok : Palette.Dim));
        }

        console.WriteLine();
    }

    /// <summary>Persist <paramref name="name"/>=<paramref name="value"/> for the user and this process.</summary>
    public static EnvVarSpec SetUserEnv(string name, string value, IUserEnvironmentStore? store = null)
    {
        var spec = GetSpec(name);
        if (value.Length == 0)
        {
            throw new EnvException($"Empty value for {spec.Name}; use fabric-tools env unset {spec.Name} to remove it.");
        }

        Write(store, s => s.Write(spec.Name, value), $"Failed to set user environment variable {spec.Name}");
        Environment.SetEnvironmentVariable(spec.Name, value);
        return spec;
    }

    /// <summary>Remove <paramref name="name"/> for the user and this process.</summary>
    public static EnvVarSpec UnsetUserEnv(string name, IUserEnvironmentStore? store = null)
    {
        var spec = GetSpec(name);
        Write(store, s => s.Delete(spec.Name), $"Failed to unset user environment variable {spec.Name}");
        Environment.SetEnvironmentVariable(spec.Name, null);
        return spec;
    }

    private static void Write(IUserEnvironmentStore? store, Action<IUserEnvironmentStore> action, string failure)
    {
        try
        {
            action(store ?? UserEnvironment.Default);
        }
        catch (PlatformNotSupportedForEnvException exc)
        {
            throw new EnvException(exc.Message, exc);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new EnvException($"{failure}: {exc.Message}", exc);
        }
    }

    /// <summary>Confirmation after set (secrets never include the value).</summary>
    public static string FormatSetConfirmation(EnvVarSpec spec, string value)
    {
        var detail = spec.Kind == EnvKind.Secret
            ? $"Set {spec.Name} in your user environment (value hidden)."
            : $"Set {spec.Name}={value} in your user environment.";
        return $"{detail}\n{NewTerminalHint}";
    }

    public static string FormatUnsetConfirmation(EnvVarSpec spec) =>
        $"Unset {spec.Name} from your user environment.\n{NewTerminalHint}";
}
