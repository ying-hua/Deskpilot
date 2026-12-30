using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeskPilot;

internal static class DesktopGuard
{
    private const uint QueryLimitedInformation = 0x1000, TokenQuery = 8, DesktopReadObjects = 1;
    private const int TokenUser = 1, TokenStatistics = 10, TokenElevation = 20, TokenIntegrityLevel = 25, TokenUiAccess = 26;

    [StructLayout(LayoutKind.Sequential)]
    private struct Statistics
    {
        internal long TokenId, AuthenticationId, ExpirationTime;
        internal uint TokenType, ImpersonationLevel, DynamicCharged, DynamicAvailable, GroupCount, PrivilegeCount;
        internal long ModifiedId;
    }

    internal static long LogonId(SafeAccessTokenHandle token)
    {
        // A numeric desktop session ID can be reused after sign-out. AuthenticationId identifies this logon.
        var size = Marshal.SizeOf<Statistics>();
        if (!GetTokenInformation(token, TokenStatistics, out Statistics info, size, out var written) || written != size)
            throw Refusal.Protected(Protection.LocalState);
        return info.AuthenticationId;
    }

    internal static void RequireInteractive()
    {
        using var current = WindowsIdentity.GetCurrent();
        if (!Environment.UserInteractive || !NormalToken(current.AccessToken) ||
            Name(GetProcessWindowStation()) != "WinSta0" || Name(GetThreadDesktop(GetCurrentThreadId())) != "Default")
            throw Refusal.Protected(Protection.DesktopAccess);
        var input = OpenInputDesktop(0, false, DesktopReadObjects);
        if (input == 0)
            throw Refusal.Protected(Protection.DesktopAccess);
        try
        {
            if (Name(input) != "Default")
                throw Refusal.Protected(Protection.DesktopAccess);
        }
        finally
        {
            CloseDesktop(input);
        }
    }

    private static string Name(nint handle)
    {
        var text = new StringBuilder(256);
        if (handle == 0 || !GetUserObjectInformationW(handle, 2, text, text.Capacity * sizeof(char), out _))
            throw Refusal.Protected(Protection.DesktopAccess);
        return text.ToString();
    }

    internal static Target TargetOf(WindowInfo info)
    {
        if (!Policy.MayList(info))
            throw Refusal.Protected(Protection.WindowPolicy);
        var hwnd = (nint)info.Id;
        var thread = GetWindowThreadProcessId(hwnd, out var pid);
        var type = new StringBuilder(256);
        if (thread == 0 || pid != info.Pid || GetClassNameW(hwnd, type, type.Capacity) == 0)
            throw Refusal.Protected(Protection.WindowUnverified);
        if (!IsWindowEnabled(hwnd))
            throw Refusal.DialogOpen();
        if (GetWindowDisplayAffinity(hwnd, out var affinity) && affinity != 0)
            throw Refusal.Protected(Protection.DisplayProtected);
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        var image = new StringBuilder(32768);
        var length = image.Capacity;
        if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _) ||
            DateTime.FromFileTimeUtc(created).Ticks != info.StartedUtcTicks ||
            !QueryFullProcessImageNameW(process, 0, image, ref length) ||
            !OpenProcessToken(process, TokenQuery, out var token))
            throw Refusal.Protected(Protection.ProcessAccess);
        using (token)
        using (var current = WindowsIdentity.GetCurrent())
        {
            if (!NormalToken(token) || current.User is not { } user || !Sid(token, TokenUser).Equals(user))
                throw Refusal.Protected(Protection.ProcessAccess);
        }
        return new Target(Identity.Of(info), thread, type.ToString(), image.ToString(), IsOpenFileDialog(hwnd, type.ToString()));
    }

    // The common Open dialog has a file name box (cmb13) next to its folder view. Message boxes and Save dialogs do not.
    private static bool IsOpenFileDialog(nint hwnd, string type)
    {
        const int fileName = 0x47C;
        var box = new StringBuilder(64);
        return type == "#32770" && GetDlgItem(hwnd, fileName) is var name && name != 0 &&
            GetClassNameW(name, box, box.Capacity) != 0 && box.ToString() == "ComboBoxEx32" &&
            FindWindowExW(hwnd, 0, "DUIViewWndClassName", null) != 0;
    }

    private static bool NormalToken(SafeAccessTokenHandle token) =>
        GetTokenInformation(token, TokenElevation, out int admin, sizeof(int), out _) && admin == 0 &&
        GetTokenInformation(token, TokenUiAccess, out int uiAccess, sizeof(int), out _) && uiAccess == 0 &&
        Sid(token, TokenIntegrityLevel).Value is "S-1-16-4096" or "S-1-16-8192";

    private static SecurityIdentifier Sid(SafeAccessTokenHandle token, int kind)
    {
        GetTokenInformation(token, kind, nint.Zero, 0, out var count);
        if (count < IntPtr.Size || count > 4096)
            throw Refusal.Protected(Protection.ProcessAccess);
        var memory = Marshal.AllocHGlobal(count);
        try
        {
            if (!GetTokenInformation(token, kind, memory, count, out _))
                throw Refusal.Protected(Protection.ProcessAccess);
            // TOKEN_USER and TOKEN_MANDATORY_LABEL both begin with a SID_AND_ATTRIBUTES.
            return new SecurityIdentifier(Marshal.ReadIntPtr(memory));
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    internal static bool BelongsTo(nint handle, Target target) =>
        handle != 0 && GetAncestor(handle, 2) == (nint)target.Owner.Id &&
        GetWindowThreadProcessId(handle, out var pid) != 0 && pid == target.Owner.Pid;

    // Another top-level window of the same process that the target owns, such as its menus.
    private static bool OwnedPopup(nint handle, Target target) =>
        handle != 0 && handle != (nint)target.Owner.Id && GetAncestor(handle, 2) == handle &&
        GetAncestor(handle, 3) == (nint)target.Owner.Id &&
        GetWindowThreadProcessId(handle, out var pid) != 0 && pid == target.Owner.Pid;

    // Menus never take activation. Dialogs and other owned windows do, and stay out of reach.
    internal static bool IsMenuWindow(nint handle, Target target)
    {
        const int style = -16, extended = -20, popup = unchecked((int)0x80000000), noActivate = 0x08000000;
        return OwnedPopup(handle, target) && (GetWindowLongW(handle, style) & popup) != 0 &&
            (GetWindowLongW(handle, extended) & noActivate) != 0;
    }

    // Chromium's GPU process puts one empty child in each window, only to present it. Nothing else foreign is accepted.
    internal static bool IsRenderSurface(nint handle, int owner, Target target)
    {
        var type = new StringBuilder(256);
        if (handle == 0 || GetAncestor(handle, 1) is var parent && parent != (nint)target.Owner.Id && !OwnedPopup(parent, target) ||
            GetClassNameW(handle, type, type.Capacity) == 0 || type.ToString() != "Intermediate D3D Window" ||
            GetWindowThreadProcessId(handle, out var pid) == 0 || pid != owner)
            return false;
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        var image = new StringBuilder(32768);
        var length = image.Capacity;
        return !process.IsInvalid && QueryFullProcessImageNameW(process, 0, image, ref length) &&
            image.ToString().Equals(target.ImagePath, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("user32.dll")]
    private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint threadId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder buffer, int size, out int needed);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder buffer, int count);
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint dialog, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowExW(nint parent, nint after, string type, string? title);
    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
    [DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, nint data, int size, out int needed);
    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int data, int size, out int needed);
    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out Statistics data, int size, out int needed);
}
