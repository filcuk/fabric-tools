using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace FabricTools.Platform;

/// <summary>Windows console launch checks (mirrors <c>console_ux.py</c>).</summary>
public static partial class ConsoleWindow
{
    private static readonly HashSet<string> Shells =
        new(["cmd", "powershell", "pwsh", "bash", "zsh", "nu", "fish", "sh"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> Hosts =
        new(["conhost", "openconsole", "windowsterminal", "wt"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when the exe was opened by double-click: its window closes with it. Never true with redirected input or output,
    /// where a script is driving and nobody could answer a prompt.
    /// </summary>
    public static bool OpenedByDoubleClick() =>
        OperatingSystem.IsWindows()
        && !Console.IsInputRedirected
        && !Console.IsOutputRedirected
        && IsAlone(ParentName(), AttachedNames(), ProcessName(Environment.ProcessId));

    /// <summary>Explorer is the parent, or no other program shares the console apart from terminal hosts.</summary>
    internal static bool IsAlone(string? parent, IReadOnlyCollection<string> attached, string? self)
    {
        if (string.Equals(parent, "explorer", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return attached.Count == 0
            ? parent is not null && Hosts.Contains(parent)
            : !attached.Any(Shells.Contains)
                && attached.All(name => Hosts.Contains(name) || string.Equals(name, self, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Keep a double-clicked window open until a key is pressed.</summary>
    public static void PauseBeforeClose()
    {
        Console.WriteLine("Press any key to close...");
        Console.ReadKey(intercept: true);
    }

    /// <summary>
    /// Write Unicode to the console whatever its code page is, so <c>·</c>, <c>…</c> and box lines are not replaced by <c>?</c>.
    /// Leaves the code page alone, and leaves redirected output in the encoding its reader expects.
    /// </summary>
    public static void UseUnicodeOutput()
    {
        if (OperatingSystem.IsWindows() && !Console.IsOutputRedirected && !Console.IsErrorRedirected)
        {
            Console.OutputEncoding = Encoding.Unicode;
        }
    }

    private static string? ProcessName(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.ProcessName;
        }
        catch (Exception exc) when (exc is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static List<string> AttachedNames()
    {
        var ids = new uint[256];
        var count = GetConsoleProcessList(ids, (uint)ids.Length);
        return count > ids.Length ? ["unknown"] : [.. ids.Take((int)count).Select(id => ProcessName((int)id)).OfType<string>()];
    }

    [SupportedOSPlatform("windows")]
    private static string? ParentName()
    {
        // PROCESS_BASIC_INFORMATION; the last field is the parent process id.
        var info = new nint[6];
        return NtQueryInformationProcess(-1, 0, info, info.Length * nint.Size, out _) == 0 ? ProcessName((int)info[5]) : null;
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleProcessList([Out] uint[] processList, uint count);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(nint process, int infoClass, [Out] nint[] info, int size, out int written);
}
