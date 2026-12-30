using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DeskPilot;

internal sealed class WindowsControlIndicator : IControlIndicator
{
    public Task<string> StartAsync(WindowInfo target, DateTimeOffset expiresUtc, bool bindToCaller, CancellationToken token) =>
        ControlIndicator.StartAsync(target, expiresUtc, bindToCaller, token);

    public bool IsActive(string id) => ControlIndicator.IsActive(id);
    public bool TargetClosed(string id) => ControlIndicator.TargetClosed(id);
    public void Stop(string id) => ControlIndicator.Stop(id);
}

internal sealed partial class TicketStore
{
    // One standalone CLI invocation owns one store. Its outer timeout may fire while a UIA call is blocked.
    private string? currentIndicator;
    internal void StopCurrentIndicator() => StopIndicator(Volatile.Read(ref currentIndicator));

    private static bool IndicatorFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or TimeoutException
            or NotSupportedException or COMException or ArgumentException or System.Security.SecurityException
            or WaitHandleCannotBeOpenedException;

    internal async Task<string> StartIndicator(WindowInfo target, DateTimeOffset expiresUtc, bool bindToCaller,
        CancellationToken token)
    {
        try
        {
            var id = await Indicator.StartAsync(target, expiresUtc, bindToCaller, token);
            if (string.IsNullOrWhiteSpace(id))
                throw Refusal.IndicatorUnavailable();
            Volatile.Write(ref currentIndicator, id);
            return id;
        }
        catch (Exception ex) when (IndicatorFailure(ex))
        {
            throw Refusal.IndicatorUnavailable();
        }
    }

    internal void RequireActive(Grant grant)
    {
        if (grant.Stopped)
            throw Refusal.TaskStopped();
        if (!grant.Control)
            return;
        if (string.IsNullOrWhiteSpace(grant.IndicatorId))
            throw Refusal.IndicatorUnavailable();
        Volatile.Write(ref currentIndicator, grant.IndicatorId);
        try
        {
            if (!Indicator.IsActive(grant.IndicatorId))
                throw Indicator.TargetClosed(grant.IndicatorId) ? Refusal.WindowClosed() : Refusal.ControlStopped();
        }
        catch (Exception ex) when (IndicatorFailure(ex))
        {
            throw Refusal.IndicatorUnavailable();
        }
    }

    internal void StopIndicator(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;
        try
        {
            Indicator.Stop(id);
        }
        catch (Exception ex) when (IndicatorFailure(ex))
        {
            throw new Refusal("interrupted", "Could not confirm indicator shutdown. Stop and verify manually.", "indicator_stop_unconfirmed");
        }
    }
}
