using System.Runtime.InteropServices;
using DeskPilot.Windowing;
using Microsoft.Win32.SafeHandles;

namespace DeskPilot.Indicator;

internal static class SessionGuard
{
    internal static SafeProcessHandle Watch(int pid, long started)
    {
        if (pid <= 0 || started <= 0 || !ProcessIdToSessionId(pid, out var owner)
            || !ProcessIdToSessionId(Environment.ProcessId, out var current) || owner != current)
            throw new InvalidOperationException("The process is not in the current session.");

        const uint queryLimitedInformation = 0x1000, synchronize = 0x100000;
        var process = OpenProcess(queryLimitedInformation | synchronize, false, pid);
        if (!process.IsInvalid && GetProcessTimes(process, out var created, out _, out _, out _)
            && DateTime.FromFileTimeUtc(created).Ticks == started && Alive(process))
            return process;
        process.Dispose();
        throw new InvalidOperationException("The watched process changed or exited.");
    }

    internal static bool Alive(SafeProcessHandle process) => WaitForSingleObject(process, 0) == 258; // WAIT_TIMEOUT

    internal static bool TargetAvailable(IndicatorRequest request, SafeProcessHandle process)
    {
        var hwnd = (nint)request.Window;
        return hwnd > 0 && request.TargetThread != 0 && Alive(process)
            && GetWindowThreadProcessId(hwnd, out var pid) == request.TargetThread && pid == request.TargetPid
            && GetAncestor(hwnd, 2) == hwnd && Visible(hwnd)
            && GetWindowDisplayAffinity(hwnd, out var affinity) && affinity == 0;
    }

    internal static bool TargetClosed(IndicatorRequest request, SafeProcessHandle process) => !Alive(process)
        || GetWindowThreadProcessId((nint)request.Window, out var pid) != request.TargetThread || pid != request.TargetPid
        || !IsWindowVisible((nint)request.Window);

    internal static bool Visible(nint window) => IsWindowVisible(window)
        && DwmGetWindowAttribute(window, 14, out var cloaked, sizeof(uint)) >= 0 && cloaked == 0;

    internal static bool OnInputDesktop()
    {
        const int receivingInput = 6; // UOI_IO, not access to desktop pixels or input events.
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        return desktop != 0 && GetUserObjectInformationW(desktop, receivingInput, out var active, sizeof(int), out _)
            && active != 0;
    }

    internal static bool Unlocked()
    {
        const int sessionInfoEx = 25;
        if (!WTSQuerySessionInformationW(0, -1, sessionInfoEx, out var info, out var length)) return false;
        try
        {
            // On x64 the WTSINFOEX_LEVEL1 union starts at offset 8. Read only its state and lock flag.
            return length >= 20 && Marshal.ReadInt32(info, 0) == 1 && Marshal.ReadInt32(info, 12) == 0
                && Marshal.ReadInt32(info, 16) == 1;
        }
        finally
        {
            WTSFreeMemory(info);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int pid, out uint session);

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exit,
        out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint thread);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, out int value, int length, out uint needed);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out uint value, int size);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, int session, int information,
        out nint buffer, out uint length);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint memory);
}
