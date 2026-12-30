using System.IO;
using System.Text.Json;
using DeskPilot.Windowing;

namespace DeskPilot.Tests;

// Private marker files let the existing cross-process test share a fake indicator without touching the desktop.
internal sealed class FakeIndicator(string root, TimeProvider clock) : IControlIndicator
{
    internal int Starts, Stops, Checks;
    internal bool FailStart, FailCheck;
    internal Action? Started;
    internal Func<bool>? StopBeforeCheck;
    internal string? LastId;
    internal DateTimeOffset Until;
    internal bool Bound;
    internal WindowInfo? Target;
    private string PathOf(string id) => Path.Combine(root, $"fixture-light-{Guid.ParseExact(id, "N"):N}");
    internal bool Running => LastId != null && File.Exists(PathOf(LastId)) && clock.GetUtcNow() < Until;

    public Task<string> StartAsync(WindowInfo target, DateTimeOffset expiresUtc, bool bindToCaller, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Starts++;
        if (FailStart)
            throw new InvalidOperationException("DoNotEcho");
        Target = target;
        Bound = bindToCaller;
        Until = expiresUtc;
        LastId = Guid.NewGuid().ToString("N");
        File.WriteAllBytes(PathOf(LastId), BitConverter.GetBytes(Until.UtcTicks));
        Started?.Invoke();
        return Task.FromResult(LastId);
    }

    public bool IsActive(string id)
    {
        Checks++;
        if (FailCheck)
            throw new IOException("DoNotEcho");
        if (StopBeforeCheck?.Invoke() == true)
            Escape();
        return File.Exists(PathOf(id)) && clock.GetUtcNow().UtcTicks < BitConverter.ToInt64(File.ReadAllBytes(PathOf(id)));
    }

    internal bool Closed;
    public bool TargetClosed(string id) => Closed;
    internal void Escape() => File.Delete(PathOf(LastId!));

    public void Stop(string id)
    {
        Stops++;
        File.Delete(PathOf(id));
    }
}

internal static partial class Checks
{
    private static void ProductionIndicator()
    {
        // Both factories are lazy: inspecting the adapter never opens live state or starts a window/hotkey.
        var cli = TicketStore.ForCurrentUser();
        var isolatedRoot = Path.Combine(AppContext.BaseDirectory, $"indicator-selection-{Guid.NewGuid():N}");
        var agent = new TicketStore(isolatedRoot, TimeProvider.System);
        Require(cli.Indicator is WindowsControlIndicator && agent.Indicator is WindowsControlIndicator &&
            !Directory.Exists(isolatedRoot), "A production factory did not select the Windows control indicator.");
    }

    private sealed class ConsentForm : IAgentConsent
    {
        internal int Windows, Launches;
        internal WindowInfo? Window;
        internal bool Control;
        internal string? App;
        internal Func<Task<bool>> Answer = () => Task.FromResult(true);

        public Task<bool> ConfirmWindowAsync(WindowInfo window, bool control, CancellationToken token)
        {
            Windows++;
            Window = window;
            Control = control;
            return Answer();
        }

        public Task<bool> ConfirmLaunchAsync(string appId, CancellationToken token)
        {
            Launches++;
            App = appId;
            return Answer();
        }
    }

    private static void AgentConsent()
    {
        var form = new ConsentForm();
        using var f = new Fixture { Consent = form };
        form.Answer = () =>
        {
            Require(f.Indicator.Starts == 0 && f.Desktop.Prompts == 0, "Control or native prompt started before host consent.");
            return Task.FromResult(true);
        };
        var initial = LocalStart(f);
        var repeated = LocalAuthorize(f);
        Require(form.Windows == 1 && form.Control && form.Window == f.Desktop.Window &&
            f.Indicator.Bound && f.Indicator.Starts == 1 && repeated.GetProperty("reused").GetBoolean() &&
            Text(initial, "expiresUtc") == Text(repeated, "expiresUtc"), "Host consent was bypassed or repeated.");
        f.Run("revoke", slot: LocalSlot);
        form.Answer = () => Task.FromResult(true);
        f.Run("apps", slot: LocalSlot);
        f.Run("launch", new { app = f.Desktop.App.Id }, LocalSlot);
        Require(form.Launches == 1 && form.App == f.Desktop.App.Id && f.Desktop.Prompts == 0 &&
            f.Desktop.Launches == 1 && f.Indicator.Starts == 1, "Launch did not use its own host confirmation.");

        foreach (var launch in new[] { false, true })
        foreach (var reason in new[] { "decline", "cancel", "timeout", "fault", "replaced" })
        {
            using var attempt = new Fixture();
            var d = attempt.Desktop;
            var prompt = new ConsentForm();
            attempt.Consent = prompt;
            prompt.Answer = () =>
            {
                switch (reason)
                {
                    case "cancel": return Task.FromCanceled<bool>(new CancellationToken(true));
                    case "timeout": return Task.FromException<bool>(new TimeoutException("DoNotEcho"));
                    case "fault": return Task.FromException<bool>(new InvalidOperationException("DoNotEcho"));
                    case "replaced":
                        d.Window = d.Window with { Pid = 999 };
                        d.App = d.App with { Package = "new-version" };
                        return Task.FromResult(true);
                    default: return Task.FromResult(false);
                }
            };
            attempt.Run(launch ? "apps" : "windows", slot: LocalSlot);
            var expected = reason switch
            {
                "cancel" or "timeout" => "interrupted",
                "fault" => "unavailable",
                "replaced" => "changed",
                _ => "denied"
            };
            Exception? failure = null;
            try
            {
                if (launch)
                    attempt.Run("launch", new { app = d.App.Id }, LocalSlot);
                else
                    LocalAuthorize(attempt);
            }
            catch (Exception ex) when (ex is Refusal or OperationCanceledException or TimeoutException or InvalidOperationException)
            {
                failure = ex;
            }
            Require(failure != null && Program.ToRefusal(failure).Code == expected &&
                !JsonSerializer.Serialize(Program.Describe(failure)).Contains("DoNotEcho"), "Consent failure was not sanitized.");
            Reject("invalid_ticket", () => attempt.Run("observe", slot: LocalSlot));
            Require(prompt.Windows + prompt.Launches == 1 && d.Launches == 0 && d.Prompts == 0 &&
                attempt.Indicator.Starts == 0, "Declined or failed host consent fell back to another approval path.");
        }
    }

    private static void ControlLifetime()
    {
        using var f = new Fixture();
        var read = f.Authorize("read");
        f.Run("observe", new { grant = read });
        f.Run("revoke", new { grant = read });
        var light = f.Indicator;
        Require(light.Starts == 0 && light.Stops == 0 && light.Checks == 0, "Read-only access started a control session.");
        var auth = LocalStart(f);
        Require(light.Starts == 1 && !light.Bound && light.Target == f.Desktop.Window && light.Running &&
            light.Until == auth.GetProperty("expiresUtc").GetDateTimeOffset() && !auth.ToString().Contains(light.LastId!),
            "Standalone indicator did not match the consent, target or expiry.");
        f.Run("windows", slot: LocalSlot);
        LocalAuthorize(f);
        var seen = f.Run("observe", slot: LocalSlot);
        f.Time.Advance(46);
        Reject("invalid_ticket", () => f.Run("click", new { revision = seen.GetProperty("revision").GetInt32(), element = 2 }, LocalSlot));
        Require(light.Running && light.Starts == 1 && light.Stops == 0 && !seen.ToString().Contains(light.LastId!),
            "Observation expiry ended, restarted or exposed the indicator.");
        f.Run("revoke", slot: LocalSlot);
        Require(!light.Running && light.Stops == 1, "Revocation left active control.");

        using (var expiring = new Fixture())
        {
            var grant = expiring.Authorize();
            var store = expiring.Store();
            store.Read<Grant>(grant);
            Require(expiring.Indicator.Running, "A new grant did not keep its indicator active.");
            expiring.Time.Advance(301);
            ExpectFailure("invalid_ticket", "grant_unavailable", () => store.Read<Grant>(grant));
            Require(!expiring.Indicator.Running && expiring.Indicator.Stops == 1, "An expired grant left control active.");
        }

        using (var timedOut = new Fixture())
        {
            var key = timedOut.Authorize();
            var store = timedOut.Store();
            store.Read<Grant>(key);
            store.StopCurrentIndicator();
            ExpectFailure("interrupted", "control_stopped", () => timedOut.Observe(key));
            timedOut.Run("revoke", new { grant = key });
        }

        foreach (var reason in new[] { "not-ready", "not-live", "identity", "late-stop" })
        {
            using var attempt = new Fixture();
            var indicator = attempt.Indicator;
            switch (reason)
            {
                case "not-ready": indicator.FailStart = true; break;
                case "not-live": indicator.FailCheck = true; break;
                case "identity": indicator.Started = () => attempt.Desktop.ThreadId++; break;
                case "late-stop": indicator.StopBeforeCheck = () => indicator.Checks == 2; break;
            }
            Reject(reason == "identity" ? "changed" : "interrupted", () => LocalStart(attempt));
            Reject("invalid_ticket", () => attempt.Run("observe", slot: LocalSlot));
            Require(!indicator.Running && attempt.Desktop.Prompts == 1 && indicator.Starts == 1 &&
                indicator.Stops == (reason == "not-ready" ? 0 : 1), "Failed setup left an indicator or grant behind.");
        }
    }

    private static void EmergencyStop()
    {
        Reject("bad_request", () => Command.Parse("key",
            JsonSerializer.SerializeToUtf8Bytes(new { revision = 1, element = 3, key = "Escape" }), local: true));
        foreach (var operation in new[] { "windows", "authorize", "observe", "click", "restore", "ocr", "output", "move", "drag" })
        {
            using var f = new Fixture();
            var d = f.Desktop;
            if (operation == "restore")
                Minimize(d);
            LocalStart(f);
            var light = f.Indicator;
            var revision = f.Run("observe", new { screenshot = operation == "drag" }, LocalSlot).GetProperty("revision").GetInt32();
            switch (operation)
            {
                case "ocr": d.DuringOcr = light.Escape; break;
                case "output": light.StopBeforeCheck = () => Directory.EnumerateFiles(f.Root, "*.png").Any(); break;
                case "click": d.BeforeFinal = light.Escape; break;
                case "restore": d.DuringRestore = light.Escape; break;
                case "move" or "drag":
                    d.AfterEvent = e =>
                    {
                        if (e.Kind == "move" && (d.LeftHeld || operation == "move"))
                        {
                            Require(light.Running, "Movement continued after the emergency stop.");
                            light.Escape();
                        }
                    };
                    break;
                default: light.Escape(); break;
            }
            ExpectFailure("interrupted", "control_stopped", () =>
            {
                switch (operation)
                {
                    case "windows" or "observe": f.Run(operation, slot: LocalSlot); break;
                    case "authorize": LocalAuthorize(f); break;
                    case "click" or "move": f.Run(operation, new { revision, element = 2 }, LocalSlot); break;
                    case "restore": f.Run("activate", new { revision }, LocalSlot); break;
                    case "output" or "ocr": f.Run("observe", new { screenshot = true, ocr = operation == "ocr" }, LocalSlot); break;
                    case "drag": f.Run("drag", new { revision, x = 168, y = 116, toX = 440, toY = 276 }, LocalSlot); break;
                }
            });
            if (operation == "drag")
                Require(!d.LeftHeld && d.Events[^1].Kind == "left-up" && d.Events.Count(e => e.Kind == "left-up") == 1,
                    "Esc left a drag held.");
            else
                Require(!Directory.EnumerateFiles(f.Root, "*.png").Any(), "An interrupted observation retained a new image.");
            ExpectFailure("interrupted", "task_stopped", () => f.Run("observe", slot: LocalSlot));
            ExpectFailure("interrupted", "task_stopped", () => LocalAuthorize(f));
            f.Run("revoke", slot: LocalSlot);
            Require(!light.Running && d.Prompts == 1 && d.Sent.Count == 0 && !d.Operations.Contains("foreground"),
                "Stopped control resumed, re-prompted or activated the window.");
        }
        using var raw = new Fixture();
        var key = raw.Authorize();
        var observation = raw.Observe(key);
        raw.Indicator.Escape();
        ExpectFailure("interrupted", "control_stopped", () => raw.Click(observation));
        ExpectFailure("interrupted", "task_stopped", () => raw.Observe(key));
        raw.Run("revoke", new { grant = key });
        Require(raw.Desktop.Sent.Count == 0 && raw.Desktop.Events.Count == 0, "Raw action ignored Esc.");
    }
}
