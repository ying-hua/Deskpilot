using System.Runtime.InteropServices;

namespace DeskPilot;

// Which key types a character in the focused control. An input method in native mode would turn letters into
// composition text, so then, and whenever its state is unknown, characters are sent as Unicode instead.
internal static class KeyboardLayout
{
    internal static Func<char, (ushort Vk, bool Shift)?> For(nint focus)
    {
        var layout = GetKeyboardLayout(GetWindowThreadProcessId(focus, 0));
        if (layout == 0 || !DirectInput(focus, layout) || CapsLock())
            return _ => null;
        return c =>
        {
            var key = VkKeyScanExW(c, layout);
            var vk = (ushort)(key & 0xFF);
            // Only plain or shifted keys, and no dead keys, which wait for the next character.
            return key == -1 || (key >> 8) is not (0 or 1) || (MapVirtualKeyExW(vk, 2, layout) & 0x80000000) != 0 ||
                MapVirtualKeyExW(vk, 0, layout) == 0 ? null : (vk, key >> 8 == 1);
        };
    }

    private static bool DirectInput(nint focus, nint layout)
    {
        const uint control = 0x283, abortIfHung = 2;
        const nint conversionMode = 1, openStatus = 5;
        const int native = 1;
        var usesInputMethod = ((int)layout & 0x3FF) is 0x04 or 0x11 or 0x12;
        var window = ImmGetDefaultIMEWnd(focus);
        if (window == 0)
            return !usesInputMethod;
        return SendMessageTimeoutW(window, control, openStatus, 0, abortIfHung, 200, out var open) != 0 && (open == 0 ||
            SendMessageTimeoutW(window, control, conversionMode, 0, abortIfHung, 200, out var mode) != 0 && (mode & native) == 0);
    }

    private static bool CapsLock()
    {
        // GetKeyState is only refreshed for a thread that reads messages. A new thread starts from the current state.
        var on = false;
        var probe = new Thread(() => on = (GetKeyState(0x14) & 1) != 0);
        probe.Start();
        probe.Join();
        return on;
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, nint process);
    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern short VkKeyScanExW(char character, nint layout);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MapVirtualKeyExW(uint code, uint kind, nint layout);
    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);
    [DllImport("imm32.dll")]
    private static extern nint ImmGetDefaultIMEWnd(nint window);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam, uint flags,
        uint timeout, out nint result);
}
