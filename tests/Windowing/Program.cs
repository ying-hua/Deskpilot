using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DeskPilot.Windowing;

internal static partial class Program
{
    private static readonly Rectangle Marker = new(39, 24, 21, 15);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--indicator"] or ["--indicator-fixture"])
            return RunIndicatorChecks(args[0] == "--indicator-fixture");

        Desktop.EnableDpiAwareness();
        Desktop.EnableDpiAwareness();
        using var target = new TestWindow(FormBorderStyle.Sizable, Color.Blue);
        target.Paint += (_, args) => args.Graphics.FillRectangle(Brushes.Lime, Marker);
        _ = target.Handle;
        var result = 1;
        target.BeginInvoke(async () =>
        {
            try
            {
                if (args is ["--minimized-fixture"])
                {
                    target.ShowBehind(1, new Rectangle(-100, 10, 180, 100));
                    ShowWindow(target.Handle, 7);
                    Console.WriteLine(target.Handle.ToInt64());
                    await Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromSeconds(8));
                    Check(!target.WasActivated, "cross-process restore did not activate the fixture");
                }
                else if (args is ["--restore-only"])
                {
                    await CheckExternalRestoreAsync();
                }
                else
                {
                    await CheckOcrAsync();
                    await CheckExternalRestoreAsync();
                    await CheckWindowsAsync(target);
                }
                result = 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
            }
            finally
            {
                Application.ExitThread();
            }
        });
        Application.Run();
        return result;
    }

    private static async Task CheckExternalRestoreAsync()
    {
        // The child supplies its own HWND over a pipe; neither process enumerates the desktop.
        var start = new ProcessStartInfo(Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe"))
        {
            Arguments = "--minimized-fixture",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the fixture.");
        try
        {
            var handle = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(long.TryParse(handle, out var id), "child window handle");
            var info = Desktop.GetWindow(id);
            Check(info.Pid == child.Id && info.StartedUtcTicks == child.StartTime.ToUniversalTime().Ticks
                && info.Minimized, "child process window identity and state");
            const int extendedStyle = -20, noActivate = 0x08000000, layered = 0x00080000;
            var style = GetWindowLongPtrW((nint)id, extendedStyle);
            Check((style & noActivate) != 0 && (style & layered) == 0, "non-layered child fixture");
            var restored = await Restore(info);
            Check(!restored.Minimized && restored == Desktop.GetWindow(id), "cross-process restore");
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Check(child.ExitCode == 0, "nonactivating child fixture");
        Console.WriteLine("PASS: nonactivating restore of an isolated non-layered child process window");
    }

    private static async Task CheckWindowsAsync(TestWindow target)
    {
        using var hidden = new TestWindow(FormBorderStyle.None, Color.Black);
        using var cover = new TestWindow(FormBorderStyle.None, Color.Red) { Owner = hidden };
        var area = Screen.PrimaryScreen!.WorkingArea;
        var bounds = new Rectangle(area.Right - 260, area.Bottom - 180, 256, 176);
        // Keep both windows behind other applications, with the solid red cover above the target.
        cover.ShowBehind(1, bounds);
        target.ShowBehind(cover.Handle, bounds);
        await Task.Delay(150);
        using var process = Process.GetCurrentProcess();
        var info = Desktop.GetWindow(target.Handle);
        Check(info.Id == target.Handle && info.Pid == Environment.ProcessId
            && info.StartedUtcTicks == process.StartTime.ToUniversalTime().Ticks
            && info.App == Path.GetFileName(Environment.ProcessPath) && info.Title == target.Text
            && !info.Minimized, "window identity");
        var coverInfo = Desktop.GetWindow(cover.Handle);
        Check(coverInfo.X <= info.X && coverInfo.Y <= info.Y
            && coverInfo.X + coverInfo.Width >= info.X + info.Width
            && coverInfo.Y + coverInfo.Height >= info.Y + info.Height, "full occlusion");
        using (var child = new Button { Parent = target, Size = new Size(8, 8) })
        {
            // Exercise the production enumeration filter without listing anyone else's HWNDs.
            var rows = WindowCatalog.Describe([target.Handle, hidden.Handle, child.Handle, cover.Handle]);
            Check(rows.SequenceEqual([info, coverInfo]), "visible top-level window selection");
            await Expect<InvalidOperationException>(() => Task.FromResult(Desktop.GetWindow(child.Handle)));
        }
        Console.WriteLine("PASS: own identity, owned popup inclusion, hidden and child filtering");

        var visible = info with { X = -720, Y = -40, Width = 360, Height = 240 };
        var snapshot = new WindowSnapshot(visible, new Rect(-728, -40, -352, 208), 1);
        Check(WindowCapture.Origin(snapshot, 360, 240) == (-720, -40)
            && WindowCapture.Origin(snapshot, 376, 248) == (-728, -40), "resize-border origins");
        await Expect<InvalidOperationException>(() => Task.FromResult(WindowCapture.Origin(snapshot, 361, 240)));
        await Expect<OperationCanceledException>(() => Desktop.CaptureAsync(info, new CancellationToken(true)));
        await Expect<InvalidOperationException>(() => Capture(info with { Pid = info.Pid + 1 }));
        await Expect<InvalidOperationException>(() => Capture(info with { StartedUtcTicks = 0 }));
        await Expect<InvalidOperationException>(() => Capture(info with { StartedUtcTicks = info.StartedUtcTicks + 1 }));
        await Expect<InvalidOperationException>(() => Capture(info with { X = info.X + 1 }));
        await Expect<InvalidOperationException>(() => Capture(info with { Width = info.Width + 1 }));
        Console.WriteLine("PASS: cancellation and stale identity/geometry rejection");

        await CheckFrameAsync(target, info);
        bounds.X = -110;
        cover.ShowBehind(1, bounds);
        target.ShowBehind(cover.Handle, bounds);
        await Task.Delay(150);
        await Expect<InvalidOperationException>(() => Capture(info));
        info = Desktop.GetWindow(target.Handle);
        Check(info.X < 0, "negative physical screen coordinate");
        await CheckFrameAsync(target, info);
        Console.WriteLine("PASS: occluded HWND capture, PNG decoding and positive/negative physical pixel mapping");

        coverInfo = Desktop.GetWindow(cover.Handle);
        if (!SetWindowDisplayAffinity(cover.Handle, 0x11))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        await Expect<UnauthorizedAccessException>(() => Capture(coverInfo));
        ShowWindow(target.Handle, 7); // SW_SHOWMINNOACTIVE
        var minimized = Desktop.GetWindow(target.Handle);
        Check(minimized.Minimized && target.WindowState == FormWindowState.Minimized, "minimized flag");
        await Expect<InvalidOperationException>(() => Capture(minimized));
        await Expect<InvalidOperationException>(() => Capture(info));
        await Expect<OperationCanceledException>(() => Desktop.RestoreAsync(minimized, new CancellationToken(true)));
        await Expect<InvalidOperationException>(() => Restore(info));
        await Expect<InvalidOperationException>(() => Restore(minimized with { Pid = minimized.Pid + 1 }));
        await Expect<InvalidOperationException>(() => Restore(minimized with { StartedUtcTicks = 0 }));
        await Expect<InvalidOperationException>(() => Restore(minimized with { StartedUtcTicks = minimized.StartedUtcTicks + 1 }));
        await Expect<InvalidOperationException>(() => Restore(minimized with { X = minimized.X + 1 }));
        await Expect<InvalidOperationException>(() => Restore(minimized with { Id = hidden.Handle }));
        Check(Desktop.GetWindow(target.Handle).Minimized, "invalid requests leave target minimized");
        target.RefuseRestore = true;
        using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
            await Expect<OperationCanceledException>(() => Desktop.RestoreAsync(minimized, cancellation.Token));
        var elapsed = Stopwatch.StartNew();
        await Expect<TimeoutException>(() => Restore(minimized));
        Check(elapsed.Elapsed < TimeSpan.FromSeconds(5) && Desktop.GetWindow(target.Handle).Minimized,
            "refused restore times out and remains minimized");
        target.RefuseRestore = false;
        var restored = await Restore(minimized);
        Check(!restored.Minimized && restored.Width > 0 && restored.Height > 0
            && restored == Desktop.GetWindow(target.Handle) && restored.Id == info.Id
            && target.WindowState != FormWindowState.Minimized && !target.WasActivated,
            "restore without activation and fresh physical bounds");
        await Expect<InvalidOperationException>(() => Restore(minimized));
        await Expect<InvalidOperationException>(() => Restore(restored));
        Console.WriteLine("PASS: nonactivating restore, stale state, identity, cancellation and refusal timeout");
        target.Dispose();
        await Expect<InvalidOperationException>(() => Capture(info));
        await Expect<InvalidOperationException>(() => Restore(minimized));
        ShowWindow(cover.Handle, 7);
        var protectedWindow = Desktop.GetWindow(cover.Handle);
        await Expect<UnauthorizedAccessException>(() => Restore(protectedWindow));
        Check(Desktop.GetWindow(cover.Handle).Minimized, "protected window remains minimized");
        var cloak = 1;
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(cover.Handle, 13, in cloak, sizeof(int)));
        Check(WindowCatalog.Describe([cover.Handle]).Count == 0, "cloaked exclusion");
        await Expect<InvalidOperationException>(() => Capture(coverInfo));
        await Expect<InvalidOperationException>(() => Restore(protectedWindow));
        Console.WriteLine("PASS: protected, minimized, closed and cloaked windows rejected");
    }

    private static async Task CheckFrameAsync(TestWindow target, WindowInfo info)
    {
        var marker = target.PointToScreen(Marker.Location);
        var frame = await Capture(info);
        using var stream = new MemoryStream(frame.Png);
        using var image = new Bitmap(stream);
        Check(image.RawFormat.Guid == System.Drawing.Imaging.ImageFormat.Png.Guid
            && image.Size == new Size(frame.Width, frame.Height), "PNG format and size");
        var x = marker.X - frame.X;
        var y = marker.Y - frame.Y;
        Check(IsGreen(image.GetPixel(x, y))
            && IsGreen(image.GetPixel(x + Marker.Width - 1, y + Marker.Height - 1))
            && IsBlue(image.GetPixel(x - 1, y)) && IsBlue(image.GetPixel(x, y - 1))
            && IsBlue(image.GetPixel(x + Marker.Width, y)) && IsBlue(image.GetPixel(x, y + Marker.Height)),
            "occluded target pixels and exact PNG-to-screen mapping");
    }

    private static Task<Frame> Capture(WindowInfo info) => Desktop.CaptureAsync(info, CancellationToken.None);
    private static Task<WindowInfo> Restore(WindowInfo info) => Desktop.RestoreAsync(info, CancellationToken.None);
    private static bool IsGreen(Color color) => color.G > 150 && color.R < 80 && color.B < 80;
    private static bool IsBlue(Color color) => color.B > 150 && color.R < 80 && color.G < 80;

    private static void Check(bool passed, string description)
    {
        if (!passed) throw new InvalidOperationException($"Failed: {description}.");
    }

    private static async Task Expect<T>(Func<Task> run) where T : Exception
    {
        try
        {
            await run();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class TestWindow : Form
    {
        internal bool WasActivated { get; private set; }
        [DefaultValue(false)]
        internal bool RefuseRestore { get; set; }

        internal TestWindow(FormBorderStyle style, Color color)
        {
            FormBorderStyle = style;
            BackColor = color;
            Text = "DeskPilot isolated capture test";
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Activated += (_, _) => WasActivated = true;
        }

        protected override void WndProc(ref Message message)
        {
            if (RefuseRestore && message.Msg == 0x13) // WM_QUERYOPEN
            {
                message.Result = 0;
                return;
            }
            base.WndProc(ref message);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                parameters.ExStyle &= ~0x40000; // WS_EX_APPWINDOW
                return parameters;
            }
        }

        internal void ShowBehind(nint insertAfter, Rectangle bounds)
        {
            const uint noActivateShow = 0x10 | 0x40;
            if (!SetWindowPos(Handle, insertAfter, bounds.X, bounds.Y, bounds.Width, bounds.Height, noActivateShow))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            Refresh();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int command);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint hwnd, int index);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, in int value, int size);
}
