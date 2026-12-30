global using System.IO;
global using System.Text.Json;
global using static DeskPilot.Agent.Tests.Checks;

using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using DeskPilot.Windowing;

namespace DeskPilot.Agent.Tests;

internal sealed class TestClock : TimeProvider
{
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private int elapsed;
    private ITimer? prompt;
    private ITimer? sweep;

    public override DateTimeOffset GetUtcNow() => now.AddSeconds(Volatile.Read(ref elapsed));
    internal void Advance(int seconds) => Interlocked.Add(ref elapsed, seconds);
    internal void TimeoutPrompt() => Require(prompt?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan) == true, "No prompt deadline.");
    internal void Sweep() => Require(sweep?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan) == true, "No cleanup timer.");

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        if (period != Timeout.InfiniteTimeSpan)
            sweep = timer;
        else if (dueTime > TimeSpan.FromMinutes(1))
            prompt = timer;
        return timer;
    }
}

internal sealed class TestIndicator(TestClock clock) : IControlIndicator
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> running = new();
    internal Func<Task>? DuringStart;
    internal bool Fail;
    internal int Starts, Stops;
    internal string? Last;
    internal bool Active => Last != null && IsActive(Last);

    public async Task<string> StartAsync(WindowInfo target, DateTimeOffset expiresUtc, bool bindToCaller, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require(bindToCaller && target.App == "Fixture.exe" && expiresUtc == clock.GetUtcNow().AddMinutes(5),
            "Control was not bound to the requesting process, target and lifetime.");
        Starts++;
        if (Fail)
            throw new InvalidOperationException("private-provider-error");
        Last = Guid.NewGuid().ToString("N");
        Require(running.TryAdd(Last, expiresUtc), "Duplicate indicator id.");
        if (DuringStart != null)
            await DuringStart();
        return Last;
    }

    public bool IsActive(string id) => running.TryGetValue(id, out var until) && clock.GetUtcNow() < until;
    public void Stop(string id) { running.TryRemove(id, out _); Stops++; }
    internal bool Closed;
    public bool TargetClosed(string id) => Closed;
    internal void Escape() => running.TryRemove(Last!, out _);
}

internal sealed class TestDesktop : IDesktop
{
    internal const string PrivateTitle = "synthetic-private-caption";
    internal const string App = "Sample_123!App";
    internal WindowInfo Window = new(3104, 5483, 789, "Fixture.exe", PrivateTitle, 120, 80, 500, 400, false);
    internal InputState Input = new(3104, 39, false);
    internal int Lists, Resolves, Inspections, Captures, Launches, NativePrompts;
    internal readonly List<string> Actions = [];
    internal Func<CancellationToken, Task>? DuringCapture;
    internal Action? DuringInspection, AfterAction;
    internal bool Hidden;
    internal string Package = "Sample_1.0";
    internal readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
    public IPointer Pointer => throw new InvalidOperationException("Unexpected pointer access.");

    public IReadOnlyList<WindowInfo> List()
    {
        Lists++;
        return [Window, Window with { Id = 99, App = "cmd.exe" }];
    }

    public LiveWindow Resolve(long id)
    {
        Resolves++;
        Require(id == Window.Id, "Unlisted window queried.");
        return new(Window, new Target(Identity.Of(Window), 21, "SampleWindow", @"C:\synthetic-private-path\" + Window.App));
    }

    public InputState State(Target target, bool dragging = false) => Input;

    public Tree Inspect(LiveWindow window)
    {
        Inspections++;
        DuringInspection?.Invoke();
        var edit = new Node(2, 1, "Edit", "示例", "demo", new Bounds(150, 150, 80, 36),
            true, Hidden, true, !Hidden, null, true, true, null, null);
        return new Tree([new Control(edit, "edit", "unchanged", null)], false);
    }

    public async Task<Frame> Capture(WindowInfo window, CancellationToken token)
    {
        Captures++;
        if (DuringCapture != null)
            await DuringCapture(token);
        return new Frame(Png, 1, 1, window.X, window.Y);
    }

    public Task<OcrPage> ReadText(Frame frame, CancellationToken token) =>
        Task.FromResult(new OcrPage("zh-CN", [new OcrLine("测试", 0, 0, 1, 1)], false));

    public Task<WindowInfo> Restore(WindowInfo window, CancellationToken token)
    {
        Actions.Add("restore");
        Window = window with { Minimized = false };
        return Task.FromResult(Window);
    }

    public long IdleMs => 5000;
    public Task<bool> RequestForeground(WindowInfo window, bool insist, CancellationToken token)
    {
        Actions.Add("activate");
        Input = Input with { Foreground = window.Id, Focus = 39 };
        return Task.FromResult(true);
    }

    public bool Confirm(string prompt)
    {
        NativePrompts++;
        // Only the independent CLI fixture may use this route. Every MCP fixture asserts zero calls.
        return true;
    }

    public Task<IReadOnlyList<InstalledApp>> Apps() => Task.FromResult<IReadOnlyList<InstalledApp>>(
        [new InstalledApp(new AppId(App, Package), "synthetic-private-display-name", () =>
        {
            Launches++;
            return Task.FromResult(true);
        })]);

    public bool Visible(Target target, Pixel point, bool inMenu = false) => true;
    public bool HitTest(ActionPlan plan) => true;
    public bool Live => false;
    public Task Pause(int milliseconds, CancellationToken token) => Task.CompletedTask;
    public bool HasFocus(ActionPlan plan) => true;
    public void Press(ActionPlan plan, Action revalidate, Action guard, Random random, CancellationToken token) => Perform(plan, revalidate);
    public void Perform(ActionPlan plan, Action revalidate)
    {
        revalidate();
        Actions.Add(plan.Command.Name);
        AfterAction?.Invoke();
    }
}

internal sealed class Fixture : IAsyncDisposable
{
    private readonly Pipe inbound = new();
    private readonly Pipe outbound = new();
    private readonly bool ownsRoot;
    private readonly CancellationTokenSource shutdown = new();
    internal readonly string Root;
    internal readonly TestClock Clock = new();
    internal readonly TestDesktop Desktop = new();
    internal readonly TestIndicator Indicator;
    internal readonly Client Peer;
    internal readonly Task Server;
    internal int Opened;

    internal Fixture(string? sharedRoot = null)
    {
        ownsRoot = sharedRoot == null;
        Root = sharedRoot ?? Path.Combine(AppContext.BaseDirectory, $"fixture-{Guid.NewGuid():N}");
        Indicator = new(Clock);
        var utf8 = new UTF8Encoding(false, true);
        Peer = new Client(new StreamWriter(inbound.Writer.AsStream(), utf8) { AutoFlush = true, NewLine = "\n" },
            new StreamReader(outbound.Reader.AsStream(), utf8));
        var host = new AgentServer(Root, Clock, () => { Opened++; return Desktop; }, Indicator);
        Server = host.RunAsync(inbound.Reader.AsStream(), outbound.Writer.AsStream(), shutdown.Token);
    }

    internal void Interrupt() => shutdown.Cancel();

    public async ValueTask DisposeAsync()
    {
        await inbound.Writer.CompleteAsync();
        await Server.WaitAsync(TimeSpan.FromSeconds(8));
        await inbound.Reader.CompleteAsync();
        await outbound.Writer.CompleteAsync();
        await outbound.Reader.CompleteAsync();
        shutdown.Dispose();
        Require(Desktop.NativePrompts == 0 && !Indicator.Active, "Left a prompt or control active.");
        if (ownsRoot && Directory.Exists(Root))
        {
            Require(!Directory.EnumerateFileSystemEntries(Root).Any(), "Private task state survived disconnection.");
            Directory.Delete(Root);
        }
    }
}
