using System.IO;
using DeskPilot.Windowing;

namespace DeskPilot.Tests;

internal sealed record TraceEvent(long AtMs, string Kind, Pixel Position, Pixel? Target = null, int? Wheel = null);

internal sealed class FakeDesktop : IDesktop, IPointer
{
    internal static WindowInfo DefaultWindow => new(31, 301, 789, "Fixture.exe", "测试夹具", -1710, 80, 500, 400, false);
    internal WindowInfo Window = DefaultWindow;
    internal InputState Input = new(31, 39, false);
    internal Frame Frame = new([1, 2, 3], 516, 416, -1718, 72);
    internal OcrPage Page = new("zh-Hans-CN", [new OcrLine("示例 Example", 12, 23, 120, 29)], false);
    internal Control Button = new(new Node(2, 1, "Button", "确定", "ok", new Bounds(-1590, 170, 80, 36),
        true, false, true, false, "invoke", false, false, null, null), "button", "original", null);
    internal Control Edit = new(new Node(3, 1, "Edit", "输入", "text", new Bounds(-1590, 220, 200, 36),
        true, false, true, true, null, true, true, null, null), "edit", "initial", null);
    internal AppId App = new("Fixture!App", "Fixture_1.0");
    internal Control? MenuItem;
    internal List<Control> Extra { get; } = [];
    public bool Live => false;
    public Task Pause(int milliseconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
    internal bool UserConsents = true, Hit = true, Truncated;
    internal int Prompts, Inspections, Captures, Launches, Listings;
    internal Action? BeforeFinal, BeforeInspect;
    internal Action? DuringOcr, DuringRestore, DuringActivation;
    internal Func<long> Idle = () => 5000;
    public long IdleMs => Idle();
    internal bool AcceptActivation = true, GainForeground = true;
    internal List<string> Operations { get; } = [];
    internal string ClassName = "FixtureClass";
    internal uint ThreadId = 34;
    internal List<ActionPlan> Sent { get; } = [];
    internal List<TraceEvent> Events { get; } = [];
    internal Func<Pixel, bool> Clear = _ => true;
    internal Action<TraceEvent>? AfterEvent;
    internal int? DelayOnce;
    internal Action? BeforeState, DuringCapture;
    internal bool LeftHeld, RightHeld;
    public IPointer Pointer => this;
    public Bounds Screen { get; set; } = new(-1920, -300, 4480, 1440);
    public Pixel Position { get; set; } = new(-1300, 430);
    public long Milliseconds { get; private set; }

    public IReadOnlyList<WindowInfo> List()
    {
        Listings++;
        return [Window, Window with { Id = 99, App = "cmd.exe" }];
    }
    public LiveWindow Resolve(long id)
    {
        Checks.Require(id == Window.Id, "An unselected window was queried.");
        return new(Window, new Target(Identity.Of(Window), ThreadId, ClassName, Path.Combine(AppContext.BaseDirectory, Window.App)));
    }
    public InputState State(Target target, bool dragging = false)
    {
        BeforeState?.Invoke();
        return Input with { Busy = Input.Busy || LeftHeld != dragging || RightHeld };
    }
    public Tree Inspect(LiveWindow window)
    {
        Inspections++;
        BeforeInspect?.Invoke();
        var root = new Control(new Node(1, 0, "Window", "测试夹具", "", new Bounds(Window.X, Window.Y, Window.Width, Window.Height),
            true, false, false, false, null, false, false, null, null), "root", "window", null);
        return new Tree(MenuItem == null ? [root, Button, Edit, .. Extra] : [root, Button, Edit, MenuItem, .. Extra], Truncated);
    }
    public Task<Frame> Capture(WindowInfo window, CancellationToken token)
    {
        Checks.Require(!window.Minimized && window == Window, "Attempted to capture a stale or minimized window.");
        Captures++;
        Operations.Add("capture");
        DuringCapture?.Invoke();
        return Task.FromResult(Frame);
    }
    public Task<OcrPage> ReadText(Frame frame, CancellationToken token)
    {
        Checks.Require(ReferenceEquals(frame, Frame), "OCR did not receive the approved capture.");
        Operations.Add("ocr");
        DuringOcr?.Invoke();
        return Task.FromResult(Page);
    }
    public Task<WindowInfo> Restore(WindowInfo window, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Checks.Require(window == Window && window.Minimized, "Restore used a stale or visible window.");
        Operations.Add("restore");
        Window = Window with { Minimized = false, X = -1710, Y = 80, Width = 500, Height = 400 };
        var result = Window;
        DuringRestore?.Invoke();
        return Task.FromResult(result);
    }
    public Task<bool> RequestForeground(WindowInfo window, bool insist, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Checks.Require(window == Window && !window.Minimized, "Activation used a stale or minimized window.");
        Operations.Add(insist ? "insist" : "foreground");
        if (AcceptActivation && GainForeground)
            Input = Input with { Foreground = Window.Id, Focus = 39 };
        DuringActivation?.Invoke();
        return Task.FromResult(AcceptActivation);
    }
    public bool Confirm(string prompt)
    {
        Prompts++;
        return UserConsents;
    }
    public Task<IReadOnlyList<InstalledApp>> Apps() =>
        Task.FromResult<IReadOnlyList<InstalledApp>>([new InstalledApp(App, "Fixture", () =>
        {
            Launches++;
            return Task.FromResult(true);
        })]);
    // The open menu covers its own area, in or outside the window.
    public bool Visible(Target target, Pixel point, bool inMenu = false) =>
        Clear(point) && (inMenu || MenuItem?.View.Bounds is not { } menu || !menu.Contains(point));
    public bool HitTest(ActionPlan plan)
    {
        Record("hit-test", plan.From);
        return Hit && plan.From is { } point && Visible(plan.Window.Target, point, plan.InMenu) && (plan.To is not { } end || Clear(end));
    }

    internal List<(long AtMs, NativeInput.Keyboard Key)> KeyEvents { get; } = [];
    internal Action? AfterKey;
    internal bool Focused = true;
    public bool EscapeDown { get; set; }
    public bool HasFocus(ActionPlan plan) => Focused;
    // Stands in for a layout with an English input mode: letters and digits have keys.
    internal static (ushort, bool)? KeyFor(char c) => char.IsAsciiLetterOrDigit(c) ? (char.ToUpperInvariant(c), char.IsAsciiLetterUpper(c)) : null;
    public void Press(ActionPlan plan, Action revalidate, Action guard, Random random, CancellationToken token)
    {
        BeforeFinal?.Invoke();
        new KeyGesture(this, NativeInput.Strokes(plan.Command, KeyFor), random, token).Run(() =>
        {
            revalidate();
            Sent.Add(plan);
        }, guard);
    }

    public void Perform(ActionPlan plan, Action revalidate)
    {
        BeforeFinal?.Invoke();
        revalidate();
        Sent.Add(plan);
        if (plan.Command.Name == "set-value")
            Edit = Edit with { ContentHash = "set to " + plan.Command.Text };
        if (plan.Command.Name == "click")
            Record("uia-" + plan.Element?.View.Click, plan.From);
    }

    private void Record(string kind, Pixel? target = null, int? wheel = null)
    {
        var entry = new TraceEvent(Milliseconds, kind, Position, target, wheel);
        Events.Add(entry);
        AfterEvent?.Invoke(entry);
    }

    public void WaitUntil(long deadline, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Milliseconds = Math.Max(Milliseconds, deadline) + (DelayOnce ?? 0);
        DelayOnce = null;
    }

    // Give the picture tiles and change the one at this PNG position.
    internal void Paint(int x, int y)
    {
        const int size = FrameTiles.Size, bytes = FrameTiles.DigestBytes;
        var columns = (Frame.Width + size - 1) / size;
        var tiles = Frame.Tiles.Length > 0 ? Frame.Tiles.ToArray() : new byte[columns * ((Frame.Height + size - 1) / size) * bytes];
        tiles[(y / size * columns + x / size) * bytes]++;
        Frame = Frame with { Tiles = tiles, Png = [.. Frame.Png, 1] };
    }

    internal int Shields;
    private sealed class Shield(FakeDesktop desktop) : IDisposable
    {
        public void Dispose() => desktop.Shields--;
    }
    public IDisposable TakeOver()
    {
        Shields++;
        return new Shield(this);
    }

    public void Send(NativeInput.Input input, Pixel? at = null)
    {
        Checks.Require(input.Type != 0 || input.Events.Mouse.Extra == MouseShield.Tag &&
            (Shields == 1 || input.Events.Mouse.Flags == 0xE001), "Untagged mouse input, or a press the user's hand could shift.");
        if (at is { } place)
            Position = place;
        if (input.Type == 1)
        {
            KeyEvents.Add((Milliseconds, input.Events.Keyboard));
            AfterKey?.Invoke();
            return;
        }
        var mouse = input.Events.Mouse;
        Checks.Require(input.Type == 0, "Unexpected keyboard event on the pointer path.");
        switch (mouse.Flags)
        {
            case 0xE001:
                Position = new Pixel(Screen.X + (int)((long)mouse.X * Screen.Width >> 16),
                    Screen.Y + (int)((long)mouse.Y * Screen.Height >> 16));
                Record("move");
                break;
            case NativeInput.LeftDown:
                Checks.Require(!LeftHeld, "Duplicate left down.");
                LeftHeld = true;
                Record("left-down");
                break;
            case NativeInput.LeftUp:
                Checks.Require(LeftHeld, "Unexpected left up.");
                LeftHeld = false;
                Record("left-up");
                break;
            case NativeInput.RightDown:
                Checks.Require(!RightHeld, "Duplicate right down.");
                RightHeld = true;
                Record("right-down");
                break;
            case NativeInput.RightUp:
                Checks.Require(RightHeld, "Unexpected right up.");
                RightHeld = false;
                Record("right-up");
                break;
            case NativeInput.Wheel:
                Record("wheel", wheel: unchecked((int)mouse.Wheel));
                break;
            default:
                throw new InvalidOperationException("Unknown or combined mouse flags.");
        }
    }
}
