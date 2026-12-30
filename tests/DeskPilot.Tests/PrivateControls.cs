using System.ComponentModel;
using System.Runtime.InteropServices;
using DeskPilot.Windowing;

namespace DeskPilot.Tests;

internal static class PrivateControls
{
    internal const string Article = "旅行者2号飞过木星，没开发动机，速度却从约10 km/s涨到20多。先猜：绕过一颗静止的星球，" +
        "飞船会变快吗？再用网球撞火车讲透引力弹弓。代价由木星支付，小到每年不足原子直径的千分之一。";

    internal static void Check()
    {
        // No SWITCHDESKTOP access, no visible parent and no physical input. Only our saved handles are inspected.
        var desktop = CreateDesktopW("DeskPilot-Uia-" + Guid.NewGuid().ToString("N"), 0, 0, 0, 0xC7, 0);
        if (desktop == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var done = new TaskCompletionSource();
        var host = new Thread(() =>
        {
            try
            {
                Attach(desktop);
                RunHost(desktop);
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        }) { IsBackground = true };
        host.Start();
        if (!host.Join(15000))
            throw new TimeoutException("Private fixture did not exit.");
        if (!CloseDesktop(desktop))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        done.Task.GetAwaiter().GetResult();
    }

    private static void Attach(nint desktop)
    {
        if (!SetThreadDesktop(desktop) || GetThreadDesktop(GetCurrentThreadId()) != desktop)
            throw new InvalidOperationException("Refusing to test UIA outside the private desktop.");
    }

    private static void RunHost(nint desktop)
    {
        var host = Make("STATIC", "Fixture", 0x80000000, 0, 0);
        try
        {
            var button = Make("BUTTON", "示例按钮", 0x50000000, host, 101);
            var edit = Make("EDIT", "示例文本", 0x50000000, host, 102);
            var password = Make("EDIT", "", 0x50000020, host, 103);
            var article = Make("STATIC", Article, 0x50000000, host, 104);
            var notice = Make("STATIC", "请先支付", 0x50000000, host, 105);
            var wordy = Make("BUTTON", Article, 0x50000000, host, 106);
            var read = new TaskCompletionSource();
            var reader = new Thread(() =>
            {
                try
                {
                    Attach(desktop);
                    var node = Inspect(button).Controls[0].View;
                    Checks.Require(node.Role == "Button" && node.Name == "示例按钮" && node.Click == "invoke",
                        "The fixture button lost its label or InvokePattern.");
                    Checks.Require(Inspect(edit).Controls[0].View.CanSetValue, "The fixture edit was not writable.");
                    // A long passage may mention a payment. A short text or a button may not, however long its label.
                    Checks.Require(Inspect(article).Controls[0].View.Role == "Text", "The fixture passage was not plain text.");
                    Checks.ExpectFailure("protected", "sensitive_label", () => Inspect(notice));
                    Checks.ExpectFailure("protected", "sensitive_label", () => Inspect(wordy));
                    Checks.ExpectFailure("protected", "sensitive_control", () => Inspect(password));
                    Checks.ExpectFailure("protected", "uia_owner_unverified", () => Inspect(edit, Environment.ProcessId + 1));
                    read.SetResult();
                }
                catch (Exception ex)
                {
                    read.SetException(ex);
                }
            }) { IsBackground = true };
            reader.Start();
            var deadline = Environment.TickCount64 + 12000;
            while (!reader.Join(5))
            {
                while (PeekMessageW(out var msg, 0, 0, 0, 1))
                    DispatchMessageW(ref msg);
                if (Environment.TickCount64 > deadline)
                    throw new TimeoutException("Private UI Automation provider timed out.");
            }
            read.Task.GetAwaiter().GetResult();
        }
        finally
        {
            if (!DestroyWindow(host))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static Tree Inspect(nint handle, int? expectedPid = null)
    {
        var info = FakeDesktop.DefaultWindow with { Id = handle, Pid = expectedPid ?? Environment.ProcessId };
        return UiaTree.Read(new LiveWindow(info, new Target(Identity.Of(info), 1, "Fixture", "Fixture.exe")));
    }

    private static nint Make(string type, string label, uint style, nint parent, nint id)
    {
        var handle = CreateWindowExW(0x08000080, type, label, style, 10, 10, 180, 40, parent, id, 0, 0);
        return handle != 0 ? handle : throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Private;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll")]
    private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowExW(uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint owner, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PeekMessageW(out Message message, nint window, uint min, uint max, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DispatchMessageW(ref Message message);
}
