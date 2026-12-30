using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DeskPilot.Windowing;

internal static class WindowRestore
{
    internal static async Task<WindowInfo> RunAsync(WindowInfo expected, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (!expected.Minimized)
            throw new InvalidOperationException("Only a minimized window can be restored.");

        var initial = WindowCatalog.ReadTarget(expected, null, requireAffinity: true);
        if (!initial.Info.Minimized || !initial.MatchesBounds(expected))
            throw new InvalidOperationException("The minimized window changed. Refresh the window details.");

        // SW_SHOWNOACTIVATE restores the normal placement without asking for foreground activation.
        const int showNoActivate = 4;
        token.ThrowIfCancellationRequested();
        if (!ShowWindowAsync((nint)expected.Id, showNoActivate))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException("Windows declined the restore request.",
                error == 0 ? null : new Win32Exception(error));
        }

        // An accepted asynchronous request is not evidence that the target has restored.
        WindowSnapshot? ready = null;
        while (true)
        {
            await Task.Delay(40, token).ConfigureAwait(false);
            var current = WindowCatalog.ReadTarget(expected, initial.ThreadId, requireAffinity: true, includeTitle: ready != null);
            token.ThrowIfCancellationRequested();
            if (current.Info.Minimized || current.Outer.Width <= 0 || current.Outer.Height <= 0)
            {
                ready = null;
                continue;
            }
            if (ready != null && current.MatchesBounds(ready.Info) && current.Outer == ready.Outer)
                return current.Info;
            ready = current;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindowAsync(nint hwnd, int command);
}
