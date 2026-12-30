using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using DeskPilot.Indicator;
using DeskPilot.Windowing;

internal static partial class Program
{
    private const int ProbeBurst = 512;
    private static readonly IndicatorHealth Healthy = new(true, true, true, true, true);

    private static int RunIndicatorChecks(bool fixture)
    {
        try
        {
            if (fixture) return ServeTestProbes();
            var artifacts = Path.GetFullPath("artifacts");
            CheckStartupRefusal(Path.Combine(artifacts, "deskpilot-indicator", "DeskPilot.Indicator.exe"));
            CheckCursorGuard(Path.Combine(artifacts, "deskpilot-indicator", "DeskPilot.Indicator.exe"));
            CheckLifetimes();
            CheckProbeBurst();
            CheckOutputPipe();
            DrawPreview(Path.Combine(artifacts, "deskpilot-indicator-preview.png"));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static IndicatorRequest MakeRequest(bool bound = false) =>
        new(Guid.NewGuid().ToString("N"), 0, 0, 0, 0, 0, 0, bound,
            DateTime.UtcNow.AddSeconds(15).Ticks, Environment.TickCount64 + 15000);

    private static Process StartPipe(string file, string arguments = "") =>
        Process.Start(new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, Arguments = arguments,
            RedirectStandardInput = true, RedirectStandardOutput = true
        }) ?? throw new InvalidOperationException("Failed to start the test peer.");

    private static void CheckStartupRefusal(string executable)
    {
        void Refused(string input, string expected)
        {
            using var child = StartPipe(executable);
            child.StandardInput.WriteLine(input);
            child.StandardInput.Close();
            Check(child.WaitForExit(5000) && child.ExitCode != 0
                && child.StandardOutput.ReadLine() == expected, "invalid helper handshake");
        }
        Refused("{}", IndicatorProtocol.Unavailable);
        // Test the real startup pipe and process checks, but never supply a target window or thread.
        using var self = Process.GetCurrentProcess();
        var created = self.StartTime.ToUniversalTime().Ticks;
        var missing = MakeRequest() with
        {
            TargetPid = self.Id, TargetStarted = created, CallerPid = self.Id, CallerStarted = created
        };
        using var stop = IndicatorProtocol.Create(missing.Id, IndicatorSignal.Stop);
        Refused(JsonSerializer.Serialize(missing), IndicatorProtocol.TargetLost);
        Check(stop.WaitOne(0) && !ControlIndicator.IsActive(missing.Id), "failed launch invalidates ID");
        Console.WriteLine("PASS: packaged helper rejects incomplete startup and absent target before UI initialization");
    }

    private static void CheckCursorGuard(string executable)
    {
        // Only the normal end, which leaves the system cursors alone.
        using var guard = StartPipe(executable, "--restore-cursor");
        Check(!guard.WaitForExit(300), "the cursor guard waits for its owner");
        guard.StandardInput.WriteLine("released");
        Check(guard.WaitForExit(5000) && guard.ExitCode == 0, "the cursor guard ends with its owner");
        Console.WriteLine("PASS: cursor guard waits for and follows its owner");
    }

    private static void CheckLifetimes()
    {
        foreach (var bad in new[]
        {
            Healthy with { CallerAlive = false }, Healthy with { TargetAlive = false },
            Healthy with { DesktopActive = false }, Healthy with { BorderVisible = false },
            Healthy with { EscapeRegistered = false }
        })
        {
            var request = MakeRequest(bound: true);
            using var starter = IndicatorProtocol.Create(request.Id, IndicatorSignal.Stop);
            using var lifetime = new IndicatorLifetime(request);
            Check(!ControlIndicator.IsActive(request.Id) && !lifetime.Activate(bad)
                && lifetime.Stopped && !ControlIndicator.IsActive(request.Id), "fail-closed readiness");
            var active = MakeRequest(bound: true);
            using var second = IndicatorProtocol.Create(active.Id, IndicatorSignal.Stop);
            using var running = new IndicatorLifetime(active);
            Check(running.Activate(Healthy) && running.Refresh(true, () => { }, () => Healthy)
                && !running.Refresh(true, () => { }, () => bad) && running.Stopped
                && !running.Refresh(true, () => { }, () => Healthy), "irrevocable loss of a bound control prerequisite");
        }

        foreach (var escape in new[] { false, true })
        {
            // Esc in the same moment as the window closes counts as Esc.
            var request = MakeRequest(bound: true);
            using var starter = IndicatorProtocol.Create(request.Id, IndicatorSignal.Stop);
            var lifetime = new IndicatorLifetime(request);
            using var done = new ManualResetEventSlim();
            Check(lifetime.Activate(Healthy), "readiness before the window closes");
            var server = Task.Run(() =>
            {
                while (!done.IsSet)
                    if (lifetime.ProbeHandle.WaitOne(20)) lifetime.Refresh(true, () => { }, () => Healthy);
            });
            Check(ControlIndicator.IsActive(request.Id) && !ControlIndicator.TargetClosed(request.Id), "an open window is not closed");
            done.Set();
            server.Wait();
            var asked = false;
            Check(!lifetime.Refresh(false, () => { if (asked && escape) lifetime.Revoke(); },
                () => { asked = true; return Healthy with { TargetAlive = false, TargetClosed = true }; }), "a closed window ends control");
            lifetime.Dispose();
            Check(!ControlIndicator.IsActive(request.Id) && ControlIndicator.TargetClosed(request.Id) == !escape, "closed window told apart from Esc");
            ControlIndicator.Stop(request.Id);
            Check(!ControlIndicator.TargetClosed(request.Id), "the signal is released");
        }

        var expired = MakeRequest() with { ExpiresUtcTicks = DateTime.UtcNow.Ticks - 1 };
        using var expiredStop = IndicatorProtocol.Create(expired.Id, IndicatorSignal.Stop);
        using var past = new IndicatorLifetime(expired);
        Check(!past.Activate(Healthy), "expired request");
        var expiring = MakeRequest() with { DeadlineMilliseconds = Environment.TickCount64 + 250 };
        using var expiringStop = IndicatorProtocol.Create(expiring.Id, IndicatorSignal.Stop);
        using var brief = new IndicatorLifetime(expiring);
        Check(brief.Activate(Healthy) && brief.Refresh(true, () => { }, () => Healthy), "short-lived handoff");
        Thread.Sleep(300);
        Check(!brief.Refresh(true, () => { }, () => Healthy) && !ControlIndicator.IsActive(expiring.Id),
            "expiry invalidates an already active indicator");
        var now = DateTime.UtcNow.Ticks;
        var ticks = Environment.TickCount64;
        var current = MakeRequest();
        Check(!current.InTime(now, current.DeadlineMilliseconds)
            && !current.InTime(now - TimeSpan.FromMinutes(5).Ticks, ticks), "monotonic expiry and clock rollback");
        using var unboundStop = IndicatorProtocol.Create(current.Id, IndicatorSignal.Stop);
        using var pending = new IndicatorLifetime(current);
        Check(pending.Activate(Healthy) && !pending.Refresh(true, () => { }, () => Healthy with { CallerAlive = false }),
            "caller exit before handoff");
        var requestA = MakeRequest();
        var requestB = MakeRequest();
        using var first = IndicatorProtocol.Create(requestA.Id, IndicatorSignal.Stop);
        using var other = IndicatorProtocol.Create(requestB.Id, IndicatorSignal.Stop);
        ControlIndicator.Stop(requestA.Id);
        ControlIndicator.Stop(requestA.Id);
        ControlIndicator.Stop("invalid");
        Check(first.WaitOne(0) && !other.WaitOne(0) && !ControlIndicator.IsActive("invalid"),
            "idempotent instance-specific stop");
        using var hung = new IndicatorLifetime(requestB);
        Check(hung.Activate(Healthy) && hung.Refresh(true, () => { }, () => Healthy), "simulated readiness");
        Check(!ControlIndicator.IsActive(requestB.Id) && hung.Stopped, "stale reply cannot authorize an unresponsive UI");
        Console.WriteLine("PASS: readiness, expiry, session loss, target loss, closed window or Esc, bound caller exit, stop isolation and liveness timeout");
    }

    private static int ServeTestProbes()
    {
        // This isolated peer only issues a fresh test ID. It accepts no caller-supplied ID or HWND.
        var request = MakeRequest();
        using var starter = IndicatorProtocol.Create(request.Id, IndicatorSignal.Stop);
        using var lifetime = new IndicatorLifetime(request);
        Check(lifetime.Activate(Healthy), "simulated cross-process activation");
        starter.Dispose();
        Console.WriteLine(request.Id);
        var count = 0;
        var escapeQueued = false;
        void Dispatch()
        {
            if (escapeQueued) lifetime.Revoke();
        }
        var handles = new[] { lifetime.StopHandle, lifetime.ProbeHandle };
        while (!lifetime.Stopped)
        {
            var probe = WaitHandle.WaitAny(handles, 100) == 1;
            if (!lifetime.Refresh(probe, Dispatch, () =>
            {
                var health = Healthy with { CallerAlive = count == 0 };
                if (probe && ++count == ProbeBurst) escapeQueued = true;
                return health;
            })) break;
        }
        return escapeQueued && lifetime.Stopped ? 0 : 1;
    }

    private static void CheckProbeBurst()
    {
        using var child = StartPipe(Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe"), "--indicator-fixture");
        child.StandardInput.Close();
        var id = child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("Test peer did not start.");
        try
        {
            var elapsed = Stopwatch.StartNew();
            for (var i = 1; i < ProbeBurst; i++)
                Check(ControlIndicator.IsActive(id), "fresh cross-process probe after unbound caller exit");
            Check(!ControlIndicator.IsActive(id), "Esc queued during a probe takes priority over its reply");
            elapsed.Stop();
            Check(child.WaitForExit(3000) && child.ExitCode == 0 && !ControlIndicator.IsActive(id), "exit invalidates ID");
            Console.WriteLine($"PASS: {ProbeBurst} consecutive cross-process probes in {elapsed.ElapsedMilliseconds} ms; simulated Esc preempts the final reply");
        }
        finally
        {
            ControlIndicator.Stop(id);
        }
    }

    private static void CheckOutputPipe()
    {
        // Stand in for a shell that reads a command's output while the longer-lived helper keeps running.
        using var shell = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var original = GetStdHandle(-11);
        Process child;
        try
        {
            SetStdHandle(-11, shell.ClientSafePipeHandle.DangerousGetHandle());
            ControlIndicator.KeepStandardHandles();
            child = StartPipe(Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe"), "--indicator-fixture");
        }
        finally
        {
            SetStdHandle(-11, original);
        }
        using (child)
        {
            var id = child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            try
            {
                shell.DisposeLocalCopyOfClientHandle();
                var end = Task.Run(() => shell.ReadByte());
                Check(end.Wait(2000) && end.Result == -1 && !child.HasExited, "helper held the command's output pipe open");
                Console.WriteLine("PASS: a running helper does not hold the command's output pipe open");
            }
            finally
            {
                ControlIndicator.Stop(id ?? "");
                child.WaitForExit(3000);
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int id);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int id, nint handle);

    private static void DrawPreview(string path)
    {
        foreach (var dpi in new uint[] { 96, 120, 192 })
        {
            var primary = dpi == 120;
            var size = primary ? new Size(1440, 900) : new Size(640, 480);
            var painter = new BorderPainter(size, dpi, primary);
            using var overlay = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using (var image = Graphics.FromImage(overlay))
            {
                foreach (var strip in painter.Strips())
                {
                    using var tile = new Bitmap(strip.Width, strip.Height, PixelFormat.Format32bppPArgb);
                    using (var surface = Graphics.FromImage(tile))
                        painter.Paint(surface, strip);
                    image.DrawImageUnscaled(tile, strip.Location);
                }
            }
            // Clear of the corners and of the notice in the middle of the top edge.
            var column = size.Width / 5;
            var edge = overlay.GetPixel(column, 0);
            Check(edge.B > edge.R && edge.A is > 140 and < 200, "soft blue edge");
            for (var y = 1; y < size.Height / 2; y++)
            {
                int outer = overlay.GetPixel(column, y - 1).A, inner = overlay.GetPixel(column, y).A;
                // Dithering may move a pixel by one level. A larger step would be a visible line.
                Check(inner <= outer + 1 && outer - inner <= 6, "gradual falloff without a line");
            }
            Check(overlay.GetPixel(column, (int)dpi / 4).A is > 40 and < 140
                && overlay.GetPixel(column, size.Height / 3).A == 0, "wide glow and transparent interior");
            Check(overlay.GetPixel(0, size.Height / 2).A > 140 && overlay.GetPixel(size.Width - 1, size.Height / 2).A > 140
                && overlay.GetPixel(column, size.Height - 1).A > 140, "all four edges");
            using var pointer = PointerPainter.Draw(dpi);
            var tip = PointerPainter.HotSpot(dpi);
            Color At(double x, double y) => pointer.GetPixel(tip.X + (int)(x * dpi / 96), tip.Y + (int)(y * dpi / 96));
            var white = Enumerable.Range(0, (int)(3 * dpi / 96)).Any(i => pointer.GetPixel(tip.X + i, tip.Y + i) is { A: > 180, R: > 200 });
            Check(white && At(6, 6) is { A: 255, R: < 20, G: < 20, B: < 20 } && At(-2, -2).A < 140,
                "black arrow, white outline and hot spot at its tip");
            Check(At(-12, 10) is { A: > 40, R: < 10, B: > 240 } && pointer.GetPixel(0, 0).A == 0
                && pointer.GetPixel(pointer.Width - 1, pointer.Height / 2).A == 0, "pointer glow fades out inside the image");
            if (!primary) continue;
            using var preview = new Bitmap(size.Width, size.Height);
            using (var graphics = Graphics.FromImage(preview))
            {
                graphics.Clear(Color.FromArgb(25, 35, 52));
                graphics.FillRectangle(Brushes.White, size.Width / 2, 0, size.Width / 2, size.Height);
                graphics.DrawImageUnscaled(overlay, Point.Empty);
                graphics.DrawImageUnscaled(pointer, size.Width / 4, size.Height / 2);
                graphics.DrawImageUnscaled(pointer, size.Width * 3 / 4, size.Height / 2);
            }
            preview.Save(path, ImageFormat.Png);
        }
        Console.WriteLine("PASS: production painter on synthetic backgrounds at 96, 120 and 192 DPI");
    }
}
