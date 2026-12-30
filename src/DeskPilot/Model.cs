using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Automation;

namespace DeskPilot;

internal static class Digest
{
    internal static string Bytes(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    internal static string Of<T>(T value) => Bytes(JsonSerializer.SerializeToUtf8Bytes(value));
}

internal sealed record Identity(long Id, int Pid, long StartedUtcTicks, string App)
{
    internal static Identity Of(WindowInfo window) => new(window.Id, window.Pid, window.StartedUtcTicks, window.App);
}

internal sealed record Target(Identity Owner, uint Thread, string ClassName, string ImagePath,
    bool OpenFileDialog = false);
internal sealed record LiveWindow(WindowInfo Info, Target Target)
{
    // Titles may count or show progress. They are still checked for sensitive words whenever the window is resolved.
    internal static bool SamePlace(WindowInfo a, WindowInfo b) => a with { Title = "" } == b with { Title = "" };
}

internal interface IAgentConsent
{
    Task<bool> ConfirmWindowAsync(WindowInfo window, bool control, CancellationToken token);
    Task<bool> ConfirmLaunchAsync(string appId, CancellationToken token);
}

internal interface IControlIndicator
{
    Task<string> StartAsync(WindowInfo target, DateTimeOffset expiresUtc, bool bindToCaller, CancellationToken token);
    bool IsActive(string id);
    // After IsActive said no: the window was closed or hidden. False for Esc and everything else.
    bool TargetClosed(string id);
    void Stop(string id);
}

internal sealed record InputState(long Foreground, long Focus, bool Busy, bool Menu = false);
internal sealed record WindowChoices(Identity[] Items);
internal sealed record AppId(string Id, string Package);
internal sealed record InstalledApp(AppId Identity, string Name, Func<Task<bool>> Launch);
internal sealed record AppChoices(AppId[] Items);
internal sealed record Grant(Target Target, bool Control, int Revision = 0, string? LocalBinding = null,
    string? IndicatorId = null, bool Stopped = false, bool UserInitiated = false);
internal sealed record FrameStamp(int X, int Y, int Width, int Height, byte[] Tiles)
{
    // How far around a point the picture must be unchanged.
    private const int Near = 8;

    // A frame without tiles can only be compared as a whole.
    internal static FrameStamp Of(Frame frame) => new(frame.X, frame.Y, frame.Width, frame.Height,
        frame.Tiles.Length > 0 ? frame.Tiles : SHA256.HashData(frame.Png));

    internal bool Matches(FrameStamp other, Pixel point)
    {
        if (X != other.X || Y != other.Y || Width != other.Width || Height != other.Height)
            return false;
        const int size = FrameTiles.Size, bytes = FrameTiles.DigestBytes;
        int columns = (Width + size - 1) / size, rows = (Height + size - 1) / size;
        if (Tiles.Length != columns * rows * bytes || other.Tiles.Length != Tiles.Length)
            return Tiles.AsSpan().SequenceEqual(other.Tiles);
        int x = point.X - X, y = point.Y - Y;
        for (var row = Math.Max(0, y - Near) / size; row <= Math.Min(Height - 1, y + Near) / size; row++)
            for (var column = Math.Max(0, x - Near) / size; column <= Math.Min(Width - 1, x + Near) / size; column++)
            {
                var at = (row * columns + column) * bytes;
                if (!Tiles.AsSpan(at, bytes).SequenceEqual(other.Tiles.AsSpan(at, bytes)))
                    return false;
            }
        return true;
    }
}

// Print covers everything about a control except where it is.
// Same names the control whatever its state, so a later step can find it after an earlier one changed the page.
internal sealed record Seen(string Print, Bounds? Area, string Same = "", string Content = "", string? Toggle = null)
{
    internal static Seen Of(Control control) =>
        new(control.Print, control.View.Bounds, control.Same, control.ContentHash, control.View.Toggle);

    // The cursor may be over the control in one look and not in the other, and many buttons then grow or lift a little.
    internal bool Is(Control control) => Print == control.Print && Close(Area, control.View.Bounds);

    internal static bool Close(Bounds? one, Bounds? other) => one == other ||
        one is { } a && other is { } b && Near(a.X, b.X) && Near(a.Y, b.Y) &&
        Near((long)a.X + a.Width, (long)b.X + b.Width) && Near((long)a.Y + a.Height, (long)b.Y + b.Height);

    private static bool Near(long a, long b) => Math.Abs(a - b) <= 8;
}

// Controls: a digest of every observed control by its number, so an action can find its own target again
// while the rest of the page keeps changing.
internal sealed record Observation(string Grant, int Revision, WindowInfo Window, InputState Input,
    IReadOnlyDictionary<int, Seen> Controls, FrameStamp? Frame, bool OcrOnly = false);

internal readonly record struct Pixel(int X, int Y);
internal readonly record struct Bounds(int X, int Y, int Width, int Height)
{
    internal Pixel Center => new(checked(X + Width / 2), checked(Y + Height / 2));
    internal bool Contains(Pixel p) => (long)p.X - X >= 0 && (long)p.X - X < Width
        && (long)p.Y - Y >= 0 && (long)p.Y - Y < Height;
}

internal sealed record Node(int Id, int Parent, string Role, string Name, string AutomationId, Bounds? Bounds,
    bool Enabled, bool Offscreen, bool Focusable, bool Focused, string? Click, bool CanSetValue, bool CanType,
    string? Toggle, bool? Selected);
// InMenu: the control sits in a menu window the application opened, not in the main window itself.
internal sealed record Control(Node View, string Runtime, string ContentHash, AutomationElement? Native, bool InMenu = false)
{
    // The number and parent only describe the position in the list and shift when other controls come or go.
    internal string Print => Digest.Of(new { View = View with { Id = 0, Parent = 0, Bounds = null }, Runtime, ContentHash })[..16];
    // Editors may report their text as their name, so the name does not count for them.
    internal string Same => Digest.Of(new { Runtime, View.Role, View.AutomationId, Name = Writable ? "" : View.Name, InMenu })[..16];
    internal bool Writable => View.CanType || View.CanSetValue;
    internal bool Usable => View.Click != null || View.CanType || View.CanSetValue;
}
internal sealed record Tree(IReadOnlyList<Control> Controls, bool Truncated)
{
    // The innermost control at a point that can be used, or else simply the innermost one.
    internal Control? Owner(Pixel point) => Controls
        .Where(c => !c.InMenu && !c.View.Offscreen && c.View.Bounds is { } area && area.Contains(point))
        .OrderByDescending(c => c.Usable).ThenBy(c => (long)c.View.Bounds!.Value.Width * c.View.Bounds.Value.Height)
        .ThenByDescending(c => c.View.Id).FirstOrDefault();

    // Web pages are mostly anonymous layout boxes. Leave them out of the answer.
    internal IEnumerable<Node> Useful()
    {
        var kept = new Dictionary<int, int> { [0] = 0 };
        foreach (var node in Controls.Select(c => c.View))
        {
            var parent = kept.GetValueOrDefault(node.Parent);
            var useful = node.Parent == 0 || node.Name.Length > 0 || node.AutomationId.Length > 0 || node.Click != null ||
                node.Focusable || node.Focused || node.CanType || node.CanSetValue;
            kept[node.Id] = useful ? node.Id : parent;
            if (useful)
                yield return node with { Parent = parent, CanSetValue = node.CanSetValue && !Command.IsPaused("set-value") };
        }
    }

    // Everything a person would notice, to tell whether the window has come to rest.
    internal string Look => Digest.Of(Controls.Select(c => new { c.Print, c.View.Bounds }));

    internal int? Focused => Controls.SingleOrDefault(c => c.View.Focused)?.View.Id;
}

internal interface IDesktop
{
    IPointer Pointer { get; }
    IReadOnlyList<WindowInfo> List();
    LiveWindow Resolve(long id);
    InputState State(Target target, bool dragging = false);
    Tree Inspect(LiveWindow window);
    Task<Frame> Capture(WindowInfo window, CancellationToken token);
    Task<OcrPage> ReadText(Frame frame, CancellationToken token);
    Task<WindowInfo> Restore(WindowInfo window, CancellationToken token);
    // insist: the user asked for this, so ask in a way that Windows also grants to a program in the background.
    Task<bool> RequestForeground(WindowInfo window, bool insist, CancellationToken token);
    // How long the keyboard and mouse have been still.
    long IdleMs { get; }
    bool Confirm(string prompt);
    Task<IReadOnlyList<InstalledApp>> Apps();
    bool Visible(Target target, Pixel point, bool inMenu = false);
    bool HitTest(ActionPlan plan);
    void Perform(ActionPlan plan, Action revalidate);
    // revalidate runs once before the first key, guard before every further one.
    void Press(ActionPlan plan, Action revalidate, Action guard, Random random, CancellationToken token);
    bool HasFocus(ActionPlan plan);
    // False in tests: time does not pass, so waiting for something is pointless.
    bool Live { get; }
    Task Pause(int milliseconds, CancellationToken token);
}

internal interface IPointer
{
    Bounds Screen { get; }
    Pixel Position { get; }
    long Milliseconds { get; }
    bool EscapeDown { get; }
    void WaitUntil(long deadline, CancellationToken token);
    // Until disposed, the user's own mouse does not move the cursor.
    IDisposable TakeOver();
    // With a position, the cursor is put there in the same step, so the user's hand cannot shift a press or release.
    void Send(NativeInput.Input input, Pixel? at = null);
}
