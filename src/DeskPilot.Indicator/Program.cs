using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DeskPilot.Windowing;

namespace DeskPilot.Indicator;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is [SystemCursor.GuardArgument]) return SystemCursor.RunGuard();
        if (args.Length != 0 || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        var status = IndicatorProtocol.Unavailable;
        try
        {
            var request = ReadRequest();
            using var lifetime = new IndicatorLifetime(request);
            if (lifetime.Stopped || !request.InTime(DateTime.UtcNow.Ticks, Environment.TickCount64))
                return Fail(status);

            // If the message thread wedges, the OS must still release this process's Esc registration.
            using var watchdog = new System.Threading.Timer(_ => Environment.Exit(3), null, 5000, Timeout.Infinite);
            status = IndicatorProtocol.TargetLost;
            using var target = SessionGuard.Watch(request.TargetPid, request.TargetStarted);
            using var caller = SessionGuard.Watch(request.CallerPid, request.CallerStarted);
            if (!SessionGuard.TargetAvailable(request, target) || !SessionGuard.OnInputDesktop() || !SessionGuard.Unlocked())
                return Fail(status);

            status = IndicatorProtocol.DisplayUnavailable;
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            if (!Application.SetHighDpiMode(HighDpiMode.PerMonitorV2)
                && !AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), -4))
                return Fail(status);
            var windows = new List<BorderWindow>();
            nint owner = 0;
            bool registered = false, notified = false;
            SystemCursor? cursor = null;
            try
            {
                var dpi = PrepareBorders(lifetime, windows);
                if (windows.Count == 0 || lifetime.Stopped) return Fail(status);
                owner = windows[0].Handle;
                notified = WTSRegisterSessionNotification(owner, 0);
                if (!notified || !SessionGuard.TargetAvailable(request, target) || !SessionGuard.Alive(caller)
                    || !SessionGuard.OnInputDesktop() || !request.InTime(DateTime.UtcNow.Ticks, Environment.TickCount64)
                    || lifetime.Stopped)
                    return Fail(IndicatorProtocol.TargetLost);
                const uint noRepeat = 0x4000, escape = 0x1B;
                registered = RegisterHotKey(owner, BorderWindow.HotkeyId, noRepeat, escape);
                if (!registered) return Fail(IndicatorProtocol.EscapeUnavailable);

                IndicatorHealth Observe() => new(SessionGuard.TargetAvailable(request, target),
                    SessionGuard.Alive(caller), SessionGuard.OnInputDesktop(),
                    windows.TrueForAll(window => window.VisibleAndIntact()), registered,
                    SessionGuard.TargetClosed(request, target));
                void Dispatch() => DispatchPending(lifetime);

                foreach (var window in windows) window.Show();
                Marshal.ThrowExceptionForHR(DwmFlush());
                Dispatch();
                var initial = Observe();
                if (!initial.BorderVisible) return Fail(status);
                if (!SessionGuard.Unlocked() || !lifetime.Activate(initial)) return Fail(IndicatorProtocol.TargetLost);

                cursor = SystemCursor.TryShow(dpi);
                status = IndicatorProtocol.Ready;
                WriteStatus(status);
                var handles = new[] { lifetime.StopHandle.SafeWaitHandle.DangerousGetHandle(),
                    lifetime.ProbeHandle.SafeWaitHandle.DangerousGetHandle() };
                const uint allInput = 0x1CFF, inputAvailable = 4;
                while (!lifetime.Stopped)
                {
                    watchdog.Change(1000, Timeout.Infinite);
                    var idle = (uint)Math.Clamp(request.DeadlineMilliseconds - Environment.TickCount64, 0, 100);
                    var wait = MsgWaitForMultipleObjectsEx(2, handles, idle, allInput, inputAvailable);
                    if (wait == 0) break;
                    if (wait is not (1 or 2 or 258)) throw new Win32Exception(Marshal.GetLastPInvokeError());
                    if (!lifetime.Refresh(wait == 1, Dispatch, Observe)) break;
                }
                return 0;
            }
            finally
            {
                lifetime.Revoke();
                cursor?.Dispose();
                if (registered) UnregisterHotKey(owner, BorderWindow.HotkeyId);
                if (notified) WTSUnRegisterSessionNotification(owner);
                foreach (var window in windows) window.Dispose();
            }
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException
            or UnauthorizedAccessException or JsonException or IOException or InvalidDataException
            or TimeoutException or NotSupportedException or WaitHandleCannotBeOpenedException)
        {
            return status == IndicatorProtocol.Ready ? 1 : Fail(status);
        }
    }

    private static IndicatorRequest ReadRequest()
    {
        var input = Task.Run(() =>
        {
            using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            var buffer = new char[1024];
            var count = reader.ReadBlock(buffer, 0, buffer.Length);
            if (count == buffer.Length) throw new InvalidDataException("Oversized indicator request.");
            return JsonSerializer.Deserialize<IndicatorRequest>(buffer.AsSpan(0, count))
                ?? throw new InvalidDataException("Missing indicator request.");
        });
        return input.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
    }

    private static void WriteStatus(string status)
    {
        using var output = Console.OpenStandardOutput();
        output.Write(Encoding.ASCII.GetBytes(status + "\n"));
        output.Flush();
    }

    private static int Fail(string status)
    {
        try
        {
            WriteStatus(status);
        }
        catch (IOException)
        {
            // The starter closed its private pipe. There is no other output channel.
            return 2;
        }
        return 1;
    }

    // Returns the primary monitor's DPI.
    private static uint PrepareBorders(IndicatorLifetime lifetime, List<BorderWindow> windows)
    {
        uint primary = 96;
        foreach (var screen in Screen.AllScreens)
        {
            var area = screen.Bounds;
            var monitor = MonitorFromPoint(new Point(area.Left + area.Width / 2, area.Top + area.Height / 2), 0);
            if (monitor == 0) throw new InvalidOperationException("Monitor disconnected.");
            Marshal.ThrowExceptionForHR(GetDpiForMonitor(monitor, 0, out var dpi, out _));
            if (screen.Primary) primary = dpi;
            var painter = new BorderPainter(area.Size, dpi, screen.Primary);
            foreach (var strip in painter.Strips())
            {
                if (lifetime.Stopped) return primary;
                var bounds = strip;
                bounds.Offset(area.Location);
                var window = new BorderWindow(lifetime, bounds);
                windows.Add(window);
                window.Paint(painter, strip);
            }
        }
        return primary;
    }

    private static void DispatchPending(IndicatorLifetime lifetime)
    {
        const uint remove = 1, quit = 0x12;
        const uint hotkey = BorderWindow.HotkeyMessage;
        if (PeekMessageW(out var message, 0, hotkey, hotkey, remove))
        {
            if (message.Id == quit) lifetime.Revoke();
            else DispatchMessageW(in message);
        }
        for (var i = 0; i < 64 && !lifetime.Stopped && PeekMessageW(out message, 0, 0, 0, remove); i++)
        {
            if (message.Id == quit) lifetime.Revoke();
            else DispatchMessageW(in message);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Position;
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("wtsapi32.dll")]
    private static extern bool WTSRegisterSessionNotification(nint window, uint flags);

    [DllImport("wtsapi32.dll")]
    private static extern bool WTSUnRegisterSessionNotification(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    private static extern bool AreDpiAwarenessContextsEqual(nint first, nint second);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(Point point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, [In] nint[] handles, uint timeout, uint mask, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PeekMessageW(out NativeMessage message, nint window, uint min, uint max, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DispatchMessageW(in NativeMessage message);
}
