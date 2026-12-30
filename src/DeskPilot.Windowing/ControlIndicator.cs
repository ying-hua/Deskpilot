using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DeskPilot.Windowing;

public static class ControlIndicator
{
    // The signal is gone with the indicator process unless someone else holds it too.
    private static readonly ConcurrentDictionary<string, EventWaitHandle> closed = new();

    public static async Task<string> StartAsync(WindowInfo target, DateTimeOffset expiresUtc, bool bindToCaller,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(target);
        token.ThrowIfCancellationRequested();
        var remaining = expiresUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || remaining > IndicatorRequest.MaximumLifetime)
            throw new ArgumentOutOfRangeException(nameof(expiresUtc), "Control must expire within five minutes.");

        var deadline = Environment.TickCount64 + (long)remaining.TotalMilliseconds;
        var window = WindowCatalog.ReadTarget(target, null, requireAffinity: true);
        using var caller = Process.GetCurrentProcess();
        var request = new IndicatorRequest(Guid.NewGuid().ToString("N"), target.Id, target.Pid,
            target.StartedUtcTicks, window.ThreadId, caller.Id, caller.StartTime.ToUniversalTime().Ticks,
            bindToCaller, expiresUtc.UtcTicks, deadline);
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "indicator", "DeskPilot.Indicator.exe"));
        if (!File.Exists(path))
            throw new FileNotFoundException("The control indicator is not installed.", path);

        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(path)!
        };
        using var stop = IndicatorProtocol.Create(request.Id, IndicatorSignal.Stop);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter((int)Math.Clamp(deadline - Environment.TickCount64, 0, 5000));
        using var cancelStartup = timeout.Token.Register(() => stop.Set());
        var started = false;
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            KeepStandardHandles();
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch the control indicator.");
            // Only the private startup pipe carries window/process metadata. No grant or command-line arguments.
            using (var input = child.StandardInput)
                await input.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), timeout.Token).ConfigureAwait(false);
            using var output = child.StandardOutput;
            var status = await output.ReadLineAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (status != IndicatorProtocol.Ready)
                throw new InvalidOperationException(status switch
                {
                    IndicatorProtocol.EscapeUnavailable => "Esc is unavailable or already registered. Control was not started.",
                    IndicatorProtocol.DisplayUnavailable => "The control border could not be displayed on every monitor.",
                    IndicatorProtocol.TargetLost => "The authorized window or its desktop is unavailable.",
                    _ => "The control indicator could not start."
                });
            if (child.HasExited || !IsActive(request.Id) || !request.InTime(DateTime.UtcNow.Ticks, Environment.TickCount64))
                throw new InvalidOperationException("The control indicator did not confirm readiness.");
            timeout.Token.ThrowIfCancellationRequested();
            started = true;
            return request.Id;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The control indicator did not become ready in time.", ex);
        }
        finally
        {
            if (!started) stop.Set();
        }
    }

    // The indicator outlives a standalone command. If it inherited the command's output pipe, the shell reading
    // that pipe would wait until control ends.
    internal static void KeepStandardHandles()
    {
        foreach (var id in new[] { -10, -11, -12 })
        {
            var handle = GetStdHandle(id);
            if (handle is not (0 or -1))
                SetHandleInformation(handle, 1, 0);
        }
    }

    public static bool IsActive(string id)
    {
        if (!IndicatorProtocol.IsId(id)) return false;
        try
        {
            using var stop = IndicatorProtocol.Open(id, IndicatorSignal.Stop);
            if (stop == null || stop.WaitOne(0)) return false;
            using var probe = IndicatorProtocol.Open(id, IndicatorSignal.Probe);
            using var reply = IndicatorProtocol.Open(id, IndicatorSignal.Reply);
            if (probe == null || reply == null) return false;
            if (!closed.ContainsKey(id) && IndicatorProtocol.Open(id, IndicatorSignal.Closed) is { } signal && !closed.TryAdd(id, signal))
                signal.Dispose();

            // Require a fresh response from the UI thread, never a cached "ready" bit.
            reply.Reset();
            probe.Set();
            if (WaitHandle.WaitAny([stop, reply], 250) == 1 && !stop.WaitOne(0)) return true;
            stop.Set();
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    public static void Stop(string id)
    {
        if (!IndicatorProtocol.IsId(id)) return;
        using var stop = IndicatorProtocol.Open(id, IndicatorSignal.Stop);
        stop?.Set();
        if (closed.TryRemove(id, out var signal)) signal.Dispose();
    }

    // Whether an indicator that is no longer active ended because its window was closed or hidden.
    // Only known to a process that has seen the indicator active.
    public static bool TargetClosed(string id)
    {
        try
        {
            return closed.TryGetValue(id, out var signal) && signal.WaitOne(0);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int id);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);
}
