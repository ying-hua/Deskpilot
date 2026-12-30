using DeskPilot.Windowing;

namespace DeskPilot.Indicator;

internal readonly record struct IndicatorHealth(bool TargetAlive, bool CallerAlive, bool DesktopActive,
    bool BorderVisible, bool EscapeRegistered, bool TargetClosed = false);

internal sealed class IndicatorLifetime : IDisposable
{
    private readonly IndicatorRequest request;
    private readonly EventWaitHandle stop;
    private EventWaitHandle? probe;
    private EventWaitHandle? reply;
    private EventWaitHandle? closed;
    private bool handedOff;

    internal IndicatorLifetime(IndicatorRequest request)
    {
        if (!IndicatorProtocol.IsId(request.Id))
            throw new InvalidOperationException("Invalid indicator identifier.");
        this.request = request;
        stop = IndicatorProtocol.Open(request.Id, IndicatorSignal.Stop)
            ?? throw new InvalidOperationException("The control request is no longer pending.");
    }

    internal WaitHandle StopHandle => stop;
    internal WaitHandle ProbeHandle => probe ?? throw new InvalidOperationException("Indicator is not ready.");
    internal bool Stopped => stop.WaitOne(0);
    internal void Revoke() => stop.Set();

    internal bool Activate(IndicatorHealth health)
    {
        if (probe != null) throw new InvalidOperationException("Indicator already activated.");
        if (!Check(health)) return false;
        probe = IndicatorProtocol.Create(request.Id, IndicatorSignal.Probe);
        reply = IndicatorProtocol.Create(request.Id, IndicatorSignal.Reply);
        closed = IndicatorProtocol.Create(request.Id, IndicatorSignal.Closed);
        return !Stopped;
    }

    internal bool Refresh(bool answerProbe, Action dispatch, Func<IndicatorHealth> observe)
    {
        // Kernel handles win over queued messages in MsgWaitForMultipleObjectsEx. Never let a
        // continuous stream of probes delay Esc, including one queued during a native check.
        dispatch();
        if (reply == null || Stopped) return false;
        var health = observe();
        // Esc pressed in the same moment counts as Esc.
        if (answerProbe || health.TargetClosed) dispatch();
        if (!Check(health)) return false;
        if (answerProbe)
        {
            reply.Set();
            handedOff = true;
        }
        return !Stopped;
    }

    private bool Check(IndicatorHealth health)
    {
        // An unbound caller is free to exit only after the initial handoff.
        if (!Stopped && health.TargetAlive && health.DesktopActive && health.BorderVisible && health.EscapeRegistered
            && (health.CallerAlive || (!request.BindToCaller && handedOff))
            && request.InTime(DateTime.UtcNow.Ticks, Environment.TickCount64))
            return true;
        if (!Stopped && health.TargetClosed) closed?.Set();
        Revoke();
        return false;
    }

    public void Dispose()
    {
        Revoke();
        reply?.Dispose();
        closed?.Dispose();
        probe?.Dispose();
        stop.Dispose();
    }
}
