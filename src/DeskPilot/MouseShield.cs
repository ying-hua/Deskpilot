using System.Runtime.InteropServices;

namespace DeskPilot;

// While a button is pressed, released or dragged, movements of the user's own mouse are dropped, so that the press
// lands exactly where it was checked. Nothing is read or stored. Buttons, the wheel and the keyboard, and with them
// Esc, pass through. Windows removes the hook by itself if this process ends.
internal sealed class MouseShield : IDisposable
{
    // Marks our own mouse input.
    internal const nuint Tag = 0x4450_4C54;
    private const uint Quit = 0x12;

    private delegate nint HookProc(int code, nint message, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData
    {
        internal int X, Y;
        internal uint Data, Flags, Time;
        internal nuint Extra;
    }

    private readonly Thread thread;
    private readonly ManualResetEventSlim ready = new();
    private uint threadId;

    internal MouseShield()
    {
        thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest };
        thread.Start();
        ready.Wait(500);
    }

    private void Run()
    {
        // Create the message queue before anyone may post to it.
        PeekMessageW(out _, 0, 0, 0, 0);
        threadId = GetCurrentThreadId();
        HookProc filter = Filter;
        // If Windows refuses the hook, the cursor is still put back before every press.
        var hook = SetWindowsHookExW(14, filter, GetModuleHandleW(0), 0);
        ready.Set();
        if (hook == 0)
            return;
        while (GetMessageW(out _, 0, 0, 0) > 0) { }
        UnhookWindowsHookEx(hook);
        GC.KeepAlive(filter);
    }

    private static nint Filter(int code, nint message, nint data) =>
        code >= 0 && message == 0x200 && Marshal.PtrToStructure<MouseData>(data).Extra != Tag
            ? 1 : CallNextHookEx(0, code, message, data);

    public void Dispose()
    {
        PostThreadMessageW(threadId, Quit, 0, 0);
        thread.Join(500);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nint W, L;
        internal uint Time;
        internal int X, Y;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetWindowsHookExW(int kind, HookProc callback, nint module, uint thread);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetMessageW(out Message message, nint window, uint first, uint last);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PeekMessageW(out Message message, nint window, uint first, uint last, uint remove);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostThreadMessageW(uint thread, uint message, nint w, nint l);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetModuleHandleW(nint name);
}
