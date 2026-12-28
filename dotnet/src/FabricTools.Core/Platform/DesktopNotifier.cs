using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FabricTools.Platform;

/// <summary>Shows a desktop notification.</summary>
public interface IDesktopNotifier
{
    /// <summary>Show it and wait until it has been on screen, or <paramref name="cancel"/>. False when it could not be shown.</summary>
    bool Show(string title, string body, bool failed, CancellationToken cancel = default);
}

/// <summary>Default notifier: notification area on Windows; none elsewhere.</summary>
public static class DesktopNotifier
{
    public static IDesktopNotifier Default { get; } =
        OperatingSystem.IsWindows() ? new WindowsDesktopNotifier() : new UnsupportedDesktopNotifier();
}

internal sealed class UnsupportedDesktopNotifier : IDesktopNotifier
{
    public bool Show(string title, string body, bool failed, CancellationToken cancel = default) => false;
}

/// <summary>
/// Balloon of a temporary notification-area icon, which Windows shows as a normal notification. Needs no app registration, but
/// removing the icon also removes the notification, so the process stays for <see cref="VisibleTime"/>.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsDesktopNotifier : IDesktopNotifier
{
    private const uint AddIcon = 0;
    private const uint ModifyIcon = 1;
    private const uint DeleteIcon = 2;
    private const uint HasIcon = 0x2;
    private const uint HasTip = 0x4;
    private const uint HasInfo = 0x10;
    private const uint InfoIcon = 0x1;
    private const uint ErrorIcon = 0x3;
    private const uint RemoveMessage = 0x1;
    private const nint MessageOnlyParent = -3;
    private const nint DefaultAppIcon = 32512;

    private static readonly TimeSpan VisibleTime = TimeSpan.FromSeconds(5);

    public bool Show(string title, string body, bool failed, CancellationToken cancel = default)
    {
        var window = CreateWindowExW(0, "STATIC", "fabric-tools", 0, 0, 0, 0, 0, MessageOnlyParent, 0, 0, 0);
        if (window == 0)
        {
            return false;
        }

        nint ownIcon = 0;
        try
        {
            if (Environment.ProcessPath is { } path)
            {
                _ = ExtractIconExW(path, 0, 0, out ownIcon, 1);
            }

            var data = new NotifyIconData
            {
                Size = (uint)sizeof(NotifyIconData),
                Window = window,
                Id = 1,
                Flags = HasIcon | HasTip,
                Icon = ownIcon != 0 ? ownIcon : LoadIconW(0, DefaultAppIcon),
            };
            Copy("fabric-tools", new Span<char>(data.Tip, 128));
            if (!Shell_NotifyIconW(AddIcon, &data))
            {
                return false;
            }

            try
            {
                data.Flags = HasInfo;
                data.InfoFlags = failed ? ErrorIcon : InfoIcon;
                Copy(title, new Span<char>(data.InfoTitle, 64));
                Copy(body, new Span<char>(data.Info, 256));
                if (!Shell_NotifyIconW(ModifyIcon, &data))
                {
                    return false;
                }

                PumpMessages(VisibleTime, cancel);
                return true;
            }
            finally
            {
                _ = Shell_NotifyIconW(DeleteIcon, &data);
            }
        }
        finally
        {
            if (ownIcon != 0)
            {
                _ = DestroyIcon(ownIcon);
            }

            _ = DestroyWindow(window);
        }
    }

    /// <summary>Null-terminated copy; text that does not fit ends in <c>…</c>.</summary>
    internal static void Copy(string text, Span<char> buffer)
    {
        buffer.Clear();
        var room = buffer.Length - 1;
        text.AsSpan(0, Math.Min(text.Length, room)).CopyTo(buffer);
        if (text.Length > room)
        {
            buffer[room - 1] = '…';
        }
    }

    /// <summary>The shell talks to the icon's window, so keep it responsive while waiting.</summary>
    private static void PumpMessages(TimeSpan duration, CancellationToken cancel)
    {
        var until = Environment.TickCount64 + (long)duration.TotalMilliseconds;
        while (Environment.TickCount64 < until && !cancel.IsCancellationRequested)
        {
            Message message;
            while (PeekMessageW(&message, 0, 0, 0, RemoveMessage) != 0)
            {
                _ = DispatchMessageW(&message);
            }

            cancel.WaitHandle.WaitOne(50);
        }
    }

    /// <summary><c>NOTIFYICONDATAW</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
        public uint State;
        public uint StateMask;
        public fixed char Info[256];
        public uint Version;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    /// <summary><c>MSG</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint message, NotifyIconData* data);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ExtractIconExW(string file, int index, nint large, out nint small, uint count);

    [LibraryImport("user32.dll")]
    private static partial nint LoadIconW(nint instance, nint name);

    [LibraryImport("user32.dll")]
    private static partial int DestroyIcon(nint icon);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(
        uint exStyle, string className, string name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll")]
    private static partial int DestroyWindow(nint window);

    [LibraryImport("user32.dll")]
    private static partial int PeekMessageW(Message* message, nint window, uint min, uint max, uint remove);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(Message* message);
}
