namespace DeskPilot.Windowing;

internal sealed record IndicatorRequest(string Id, long Window, int TargetPid, long TargetStarted, uint TargetThread,
    int CallerPid, long CallerStarted, bool BindToCaller, long ExpiresUtcTicks, long DeadlineMilliseconds)
{
    internal static readonly TimeSpan MaximumLifetime = TimeSpan.FromMinutes(5);

    internal bool InTime(long utcTicks, long milliseconds) =>
        ExpiresUtcTicks > utcTicks && ExpiresUtcTicks - utcTicks <= MaximumLifetime.Ticks
        && DeadlineMilliseconds > milliseconds && DeadlineMilliseconds - milliseconds <= MaximumLifetime.TotalMilliseconds;
}

// Closed: control ended because the window went away, not because someone pressed Esc.
internal enum IndicatorSignal { Stop, Probe, Reply, Closed }

internal static class IndicatorProtocol
{
    internal const string Ready = "ready";
    internal const string Unavailable = "unavailable";
    internal const string EscapeUnavailable = "escape_unavailable";
    internal const string DisplayUnavailable = "display_unavailable";
    internal const string TargetLost = "target_lost";

    private static readonly NamedWaitHandleOptions Scope = new() { CurrentUserOnly = true, CurrentSessionOnly = true };

    internal static bool IsId(string id) => id is { Length: 32 } && Guid.TryParseExact(id, "N", out var value)
        && value != Guid.Empty && value.ToString("N") == id;

    private static string Name(string id, IndicatorSignal signal) => $"DeskPilot.Indicator.v1.{id}.{signal}";

    internal static EventWaitHandle Create(string id, IndicatorSignal signal)
    {
        var mode = signal == IndicatorSignal.Probe ? EventResetMode.AutoReset : EventResetMode.ManualReset;
        var handle = new EventWaitHandle(false, mode, Name(id, signal), Scope, out var created);
        if (created) return handle;
        handle.Dispose();
        throw new InvalidOperationException("The indicator instance already exists.");
    }

    internal static EventWaitHandle? Open(string id, IndicatorSignal signal) =>
        EventWaitHandle.TryOpenExisting(Name(id, signal), Scope, out var handle) ? handle : null;
}
