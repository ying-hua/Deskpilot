using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeskPilot.Windowing;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Rect(int Left, int Top, int Right, int Bottom)
{
    internal int Width => Right - Left;
    internal int Height => Bottom - Top;
}

internal sealed record WindowSnapshot(WindowInfo Info, Rect Outer, uint ThreadId)
{
    internal bool MatchesBounds(WindowInfo expected) => Info.X == expected.X && Info.Y == expected.Y
        && Info.Width == expected.Width && Info.Height == expected.Height;
}

internal static class WindowCatalog
{
    private static readonly nint PerMonitorV2 = -4;
    private const uint Root = 2;
    private const uint ExtendedFrameBounds = 9;
    private const uint Cloaked = 14;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public uint Length, Flags, ShowCommand;
        public int MinX, MinY, MaxX, MaxY;
        public Rect NormalPosition;
    }

    internal static void EnableDpiAwareness()
    {
        // A manifest or an earlier call may already have fixed the process DPI mode.
        if (!SetProcessDpiAwarenessContext(PerMonitorV2) && Marshal.GetLastPInvokeError() != 5)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        SetDpi(PerMonitorV2);
    }

    private static nint SetDpi(nint context)
    {
        var previous = SetThreadDpiAwarenessContext(context);
        return previous != 0 ? previous : throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    // Never keep a thread DPI override across an await.
    internal readonly ref struct PhysicalPixels()
    {
        private readonly nint previous = SetDpi(PerMonitorV2);
        public void Dispose() => SetDpi(previous);
    }

    internal static IReadOnlyList<WindowInfo> Enumerate()
    {
        var handles = new List<nint>();
        if (!EnumWindows((hwnd, _) => { handles.Add(hwnd); return true; }, 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return Describe(handles);
    }

    internal static IReadOnlyList<WindowInfo> Describe(IEnumerable<nint> handles)
    {
        using var dpi = new PhysicalPixels();
        var session = CurrentSession();
        var result = new List<WindowInfo>();
        foreach (var hwnd in handles)
        {
            // A window may have disappeared, been hidden, or denied process queries.
            if (TryRead(hwnd, session, includeTitle: true, out _) is { } window)
                result.Add(window.Info);
        }
        return result;
    }

    internal static WindowSnapshot Read(long id, bool includeTitle = true)
    {
        if (id <= 0)
            throw new ArgumentOutOfRangeException(nameof(id), "Expected a positive window handle.");
        using var dpi = new PhysicalPixels();
        return TryRead((nint)id, CurrentSession(), includeTitle, out var reason)
            ?? throw new InvalidOperationException(reason);
    }

    internal static WindowSnapshot ReadTarget(WindowInfo expected, uint? threadId, bool requireAffinity, bool includeTitle = false)
    {
        if (expected.Pid <= 0 || expected.StartedUtcTicks <= 0)
            throw new InvalidOperationException("Cannot use a window with an unverified process identity.");

        var snapshot = Read(expected.Id, includeTitle);
        var actual = snapshot.Info;
        if (actual.Pid != expected.Pid || actual.StartedUtcTicks != expected.StartedUtcTicks
            || !string.Equals(actual.App, expected.App, StringComparison.OrdinalIgnoreCase)
            || (threadId.HasValue && snapshot.ThreadId != threadId))
            throw new InvalidOperationException("The window's process identity has changed.");

        // Only WGC enforces protection independently when affinity is not queryable.
        if (GetWindowDisplayAffinity((nint)actual.Id, out var affinity))
        {
            if (affinity != 0)
                throw new UnauthorizedAccessException("The target window has enabled display protection.");
        }
        else if (requireAffinity)
        {
            throw new UnauthorizedAccessException("The target window's display protection could not be verified.");
        }
        return snapshot;
    }

    private static uint CurrentSession()
    {
        if (!ProcessIdToSessionId(Environment.ProcessId, out var session))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return session;
    }

    private static WindowSnapshot? TryRead(nint hwnd, uint session, bool includeTitle, out string reason)
    {
        reason = "The window has closed or is not a visible top-level application window.";
        var thread = GetWindowThreadProcessId(hwnd, out var pid);
        if (thread == 0 || pid <= 0 || hwnd == GetDesktopWindow() || hwnd == GetShellWindow()
            || GetAncestor(hwnd, Root) != hwnd || !IsWindowVisible(hwnd))
            return null;

        reason = "The window is cloaked or its visibility cannot be verified.";
        if (DwmGetWindowAttribute(hwnd, Cloaked, out uint cloaked, sizeof(uint)) < 0 || cloaked != 0)
            return null;

        reason = "The window's process identity or current session cannot be verified.";
        if (!ProcessIdToSessionId(pid, out var ownerSession) || ownerSession != session)
            return null;
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _) || created <= 0)
            return null;
        var path = new StringBuilder(32768);
        var length = path.Capacity;
        if (!QueryFullProcessImageNameW(process, 0, path, ref length) || length == 0)
            return null;
        var app = Path.GetFileName(path.ToString());
        if (app.Length == 0)
            return null;
        if (app.Equals("DeskPilot.Indicator.exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = "The control indicator is not a target window.";
            return null;
        }

        // Same-process title queries send synchronous messages; sample the show state afterwards.
        var title = includeTitle ? ReadTitle(hwnd) : string.Empty;
        reason = "The window's show state cannot be verified.";
        var placement = new WindowPlacement { Length = (uint)Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(hwnd, ref placement))
            return null;
        const uint showMinimized = 2, minimize = 6, showMinNoActive = 7, forceMinimize = 11;
        var minimized = IsIconic(hwnd)
            || placement.ShowCommand is showMinimized or minimize or showMinNoActive or forceMinimize;
        reason = "The window's physical frame bounds cannot be verified.";
        if (!GetWindowRect(hwnd, out var outer))
            return null;
        if (DwmGetWindowAttribute(hwnd, ExtendedFrameBounds, out Rect bounds, Marshal.SizeOf<Rect>()) < 0
            || bounds.Width <= 0 || bounds.Height <= 0)
        {
            if (!minimized)
                return null;
            bounds = outer;
        }

        reason = "The window closed or changed owners while its details were being read.";
        if (GetWindowThreadProcessId(hwnd, out var currentPid) != thread || currentPid != pid
            || !GetExitCodeProcess(process, out var exitCode) || exitCode != StillActive)
            return null;

        var info = new WindowInfo(hwnd, pid, DateTime.FromFileTimeUtc(created).Ticks, app, title,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height, minimized);
        return new WindowSnapshot(info, outer, thread);
    }

    private static string ReadTitle(nint hwnd)
    {
        var title = new StringBuilder(Math.Clamp(GetWindowTextLengthW(hwnd) + 1, 256, 32768));
        GetWindowTextW(hwnd, title, title.Capacity);
        return title.ToString();
    }

    private delegate bool EnumWindowsCallback(nint window, nint parameter);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(nint context);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);

    [DllImport("user32.dll")]
    private static extern nint GetDesktopWindow();

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint hwnd, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out Rect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowTextLengthW(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int length);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out Rect value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out uint value, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(int pid, out uint session);

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
        StringBuilder path, ref int length);
}
