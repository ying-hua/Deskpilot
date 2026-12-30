using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace DeskPilot;

internal sealed class WindowsDesktop(IPointer pointer) : IDesktop
{
    public IPointer Pointer { get; } = pointer;

    public IReadOnlyList<WindowInfo> List()
    {
        DesktopGuard.RequireInteractive();
        return Desktop.ListWindows();
    }

    public LiveWindow Resolve(long id)
    {
        DesktopGuard.RequireInteractive();
        var window = Desktop.GetWindow(id);
        return new(window, DesktopGuard.TargetOf(window));
    }

    public bool Confirm(string prompt)
    {
        DesktopGuard.RequireInteractive();
        const uint yesNo = 4, warning = 0x30, defaultNo = 0x100, foreground = 0x10000, topmost = 0x40000;
        var answer = MessageBoxW(0, prompt, "DeskPilot · 仅限用户确认", yesNo | warning | defaultNo | foreground | topmost);
        if (answer == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return answer == 6;
    }

    public Tree Inspect(LiveWindow window) => UiaTree.Read(window);
    public Task<Frame> Capture(WindowInfo window, CancellationToken token) => Desktop.CaptureAsync(window, token);
    public Task<OcrPage> ReadText(Frame frame, CancellationToken token) => Desktop.ReadTextAsync(frame, token);
    public Task<WindowInfo> Restore(WindowInfo window, CancellationToken token) => Desktop.RestoreAsync(window, token);

    public async Task<bool> RequestForeground(WindowInfo window, bool insist, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var hwnd = (nint)window.Id;
        if (!SetForegroundWindow(hwnd))
        {
            if (!insist)
                return false;
            // Windows grants it only to the program that had the last input. An empty mouse event, which neither
            // moves the cursor nor presses anything, is enough for that.
            Pointer.Send(NativeInput.Pointer(0));
            if (!SetForegroundWindow(hwnd))
                return false;
        }
        // Wait for the request to take effect.
        for (var i = 0; i < 30 && GetForegroundWindow() != hwnd; i++)
            await Task.Delay(25, token);
        // Keyboard focus settles a moment after the window comes forward.
        await Task.Delay(120, token);
        return GetForegroundWindow() == hwnd;
    }

    public long IdleMs
    {
        get
        {
            var last = new LastInput { Size = Marshal.SizeOf<LastInput>() };
            return GetLastInputInfo(ref last) ? unchecked((uint)Environment.TickCount - last.Time) : 0;
        }
    }

    private static readonly int[] HeldKeys = [2, 4, 5, 6, 0x10, 0x11, 0x12, 0x1B, 0x5B, 0x5C];

    public InputState State(Target target, bool dragging = false)
    {
        var foreground = GetForegroundWindow();
        var gui = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        if (foreground == 0 || !GetGUIThreadInfo(0, ref gui) || gui.Active != foreground)
            throw Refusal.Changed();
        if (foreground != GetForegroundWindow())
            throw Refusal.Changed();
        var focus = foreground == (nint)target.Owner.Id ? gui.Focus : 0;
        if (focus != 0 && !DesktopGuard.BelongsTo(focus, target))
            throw Refusal.Protected(Protection.FocusOwnerUnverified);
        // An open menu captures the mouse. That is not the user holding a button.
        var menu = !dragging && foreground == (nint)target.Owner.Id && DesktopGuard.IsMenuWindow(gui.Capture, target);
        var foreignCapture = gui.Capture != 0 && !menu && (!dragging || !DesktopGuard.BelongsTo(gui.Capture, target));
        var busy = (gui.Flags & 0x1E) != 0 || foreignCapture || gui.Menu != 0 || gui.MoveSize != 0 ||
            (GetAsyncKeyState(1) < 0) != dragging || HeldKeys.Any(vk => GetAsyncKeyState(vk) < 0);
        return new(foreground, focus, busy, menu);
    }

    public bool Visible(Target target, Pixel point, bool inMenu = false) => GetClipCursor(out var clip) &&
        point.X >= clip.Left && point.Y >= clip.Top && point.X < clip.Right && point.Y < clip.Bottom &&
        MonitorFromPoint(point, 0) != 0 && WindowFromPhysicalPoint(point) is var hit &&
        (DesktopGuard.BelongsTo(hit, target) || inMenu && DesktopGuard.IsMenuWindow(hit, target));

    public bool HitTest(ActionPlan plan)
    {
        var target = plan.Window.Target;
        var inMenu = plan.InMenu;
        if (plan.From is not { } point || !Visible(target, point, inMenu) || !UiaTree.Hits(plan.Window, point, plan.Element))
            return false;
        if (plan.To is not { } end)
            return Visible(target, point, inMenu);
        return Visible(target, end) && UiaTree.Hits(plan.Window, end, null) && Visible(target, point);
    }

    public void Perform(ActionPlan plan, Action revalidate)
    {
        switch (plan.Command.Name)
        {
            case "click" or "set-value" or "focus":
                UiaTree.Dispatch(plan, revalidate);
                break;
            default:
                throw Refusal.Request();
        }
    }

    public void Press(ActionPlan plan, Action revalidate, Action guard, Random random, CancellationToken token)
    {
        var strokes = NativeInput.Strokes(plan.Command, plan.Command.Name == "type"
            ? KeyboardLayout.For((nint)State(plan.Window.Target).Focus) : _ => null);
        new KeyGesture(Pointer, strokes, random, token).Run(revalidate, guard);
    }

    public bool Live => true;
    public Task Pause(int milliseconds, CancellationToken token) => Task.Delay(milliseconds, token);
    public bool HasFocus(ActionPlan plan) => UiaTree.HasFocus(plan.Element);

    private static readonly string[] Families =
    [
        "Microsoft.WindowsCalculator_8wekyb3d8bbwe",
        "Microsoft.WindowsNotepad_8wekyb3d8bbwe",
        "Microsoft.Paint_8wekyb3d8bbwe"
    ];

    public async Task<IReadOnlyList<InstalledApp>> Apps()
    {
        DesktopGuard.RequireInteractive();
        var manager = new PackageManager();
        var apps = new List<InstalledApp>();
        foreach (var family in Families)
        {
            foreach (var package in manager.FindPackagesForUser(string.Empty, family))
            {
                if (package.Id.FamilyName != family || package.IsDevelopmentMode || package.IsFramework ||
                    package.IsResourcePackage || package.SignatureKind is not (PackageSignatureKind.System or PackageSignatureKind.Store) ||
                    !package.Status.VerifyIsOK())
                    continue;
                foreach (var entry in await package.GetAppListEntriesAsync())
                {
                    if (entry.AppUserModelId != family + "!App")
                        continue;
                    var id = new AppId(entry.AppUserModelId, package.Id.FullName);
                    apps.Add(new InstalledApp(id, Policy.Label(entry.DisplayInfo.DisplayName), async () =>
                    {
                        DesktopGuard.RequireInteractive();
                        return await entry.LaunchAsync();
                    }));
                }
            }
        }
        return apps;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        internal int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        internal int Size;
        internal uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        internal int Size, Flags;
        internal nint Active, Focus, Capture, Menu, MoveSize, Caret;
        internal Rect CaretBounds;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint flags);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiInfo info);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    private static extern nint WindowFromPhysicalPoint(Pixel point);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(Pixel point, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetClipCursor(out Rect rectangle);
}
