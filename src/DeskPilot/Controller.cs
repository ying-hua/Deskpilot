using System.Text.Json.Serialization;
using System.Windows.Automation;

namespace DeskPilot;

internal sealed class Controller(TicketStore tickets, IDesktop desktop, TicketStore.Relay? relay = null,
    Random? motionRandom = null, IAgentConsent? agentConsent = null)
{
    // Set just before anything reaches the application. Until then a step may safely be tried again.
    private bool sent;
    // The window as an action last saw it before acting, to notice what the action changed.
    private Tree? before;

    internal async Task<object> Run(Command command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? activeGrant = null;
        try
        {
            if (relay != null)
                command = relay.Bind(command);
            if (relay?.Reuse is { } saved)
                return Reuse(command, saved, token);
            switch (command.Name)
            {
                case "windows": return Windows();
                case "authorize":
                    var (granted, grantKey) = await Authorize(command, token);
                    if (command.Then == "none")
                        return granted;
                    relay?.Follow();
                    activeGrant = grantKey;
                    return granted with { After = await After(grantKey, command.Then, null, token) };
                case "observe":
                    activeGrant = command.Token;
                    return await Observe(command, token);
                case "revoke": return Revoke(command.Token);
                case "apps": return await Apps();
                case "launch": return await Launch(command, token);
                default:
                    var receipt = tickets.Read<Observation>(command.Token, consume: true);
                    activeGrant = receipt.Value.Grant;
                    return command.Name == "steps" ? await RunSteps(command, receipt, token) : await RunOne(command, receipt, token);
            }
        }
        catch (Exception ex) when (EndsControl(Program.ToRefusal(ex)))
        {
            if ((activeGrant ?? relay?.ActiveKey) is not { } key)
                throw;
            var refusal = Cause(ex, key);
            tickets.StopGrant(key);
            if (refusal.Reason == Program.ToRefusal(ex).Reason)
                throw;
            throw refusal;
        }
    }

    // A window that goes away makes all kinds of calls fail. The indicator knows whether that was the reason, or Esc.
    private Refusal Cause(Exception ex, string key)
    {
        var refusal = Program.ToRefusal(ex);
        if (refusal.Code is "unavailable" or "protected" || refusal.Reason == "window_identity_changed")
            try
            {
                tickets.Read<Grant>(key);
            }
            catch (Refusal cause) when (cause.Reason is "window_closed" or "control_stopped")
            {
                return new Refusal(cause.Code, cause.Message, cause.Reason) { Done = refusal.Done, Restored = refusal.Restored };
            }
        return refusal;
    }

    private static bool EndsControl(Refusal failure) => EndsControl(failure.Code, failure.Reason);

    internal static bool EndsControl(string code, string reason) =>
        reason == "window_identity_changed" ||
        (reason != "task_stopped" && code is "interrupted" or "protected" or "denied"
            or "input_incomplete" or "unavailable" or "internal_error" or "closed");

    private string? Expose(Issued? issued, int revision = 0)
    {
        if (relay == null)
            return issued?.Token;
        relay.Remember(issued, revision);
        return null;
    }

    private static object Candidate(WindowInfo w) => new { w.Id, w.App, w.Pid, w.X, w.Y, w.Width, w.Height, w.Minimized };

    private object Windows()
    {
        var windows = desktop.List().Where(Policy.MayList).ToArray();
        var choices = new WindowChoices(windows.Select(Identity.Of).ToArray());
        var issued = windows.Length == 0 ? null : tickets.Issue(choices, 120);
        var candidates = windows.Select(Candidate);
        var ticket = Expose(issued);
        var expiresUtc = issued?.ExpiresUtc;
        if (relay == null)
            return new { ok = true, windows = candidates, ticket, expiresUtc };
        return new { ok = true, windows = candidates, ticket, expiresUtc, authorized = false };
    }

    private object Reuse(Command command, Saved<Grant> saved, CancellationToken token)
    {
        var grant = saved.Value;
        var window = Resolve(grant.Target.Owner.Id);
        if (window.Target != grant.Target)
            throw Refusal.IdentityChanged();
        var input = desktop.State(grant.Target);
        EnsureCurrent(command.Token, grant, window, input, token);
        var access = grant.Control ? "control" : "read";
        if (command.Name == "windows")
            return new { ok = true, authorized = true, windows = new[] { Candidate(window.Info) }, ticket = (string?)null,
                access, saved.ExpiresUtc, next = "observe" };
        return new { ok = true, reused = true, grant = (string?)null, access, saved.ExpiresUtc };
    }

    private LiveWindow Resolve(long id)
    {
        var live = desktop.Resolve(id);
        Policy.CheckWindow(live);
        return live;
    }

    private async Task Confirm(Command command, string prompt, Func<IAgentConsent, Task<bool>> ask, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // The user's own request is the consent. Only a request the agent came up with is put to the user.
        if (command.UserInitiated)
            return;
        // An injected host is the only consent channel for its request, even if its form fails.
        var approved = agentConsent == null
            ? desktop.Confirm(prompt)
            : await ask(agentConsent).WaitAsync(TimeSpan.FromSeconds(120), token);
        token.ThrowIfCancellationRequested();
        if (!approved)
            throw new Refusal("denied", "The user did not grant permission. Stop.");
    }

    private async Task<(Granted, string)> Authorize(Command command, CancellationToken token)
    {
        var choices = tickets.Read<WindowChoices>(command.Token, consume: true);
        var identity = choices.Value.Items.SingleOrDefault(w => w.Id == command.Window) ?? throw Refusal.SelectionUnavailable();
        var window = Resolve(identity.Id);
        if (window.Target.Owner != identity)
            throw Refusal.Changed();
        var scope = command.Control ? "读取控件、单窗截图和本机文字识别，还原、激活窗口并操作控件和键鼠。蓝边表示控制有效，按 Esc 立即断开" : "只读控件、单窗截图和本机文字识别，不可操作";
        await Confirm(command, $"Agent 自行提出使用 DeskPilot，需要你同意。\n\n仅授权下列窗口 5 分钟：{scope}。\n\n程序：{Policy.Label(window.Target.ImagePath, 512)}\n" +
            $"PID：{identity.Pid}    HWND：{identity.Id}\n窗口标题（不可信）：「{Policy.Label(window.Info.Title)}」\n\n" +
            "仅在你同意这次操作、目标和权限正确时选择“是”。不要授权敏感内容、认证、终端或安全设置。",
            consent => consent.ConfirmWindowAsync(window.Info, command.Control, token), token);
        tickets.CheckExpiry(choices);
        // Someone who was asked approved the title as well. Otherwise it may change, like on a page that shows progress.
        if (Resolve(identity.Id) is var asked && (command.UserInitiated ? !Same(asked, window) : asked != window))
            throw Refusal.Changed();
        token.ThrowIfCancellationRequested();
        var expires = tickets.Now.AddSeconds(TicketStore.GrantSeconds);
        string? indicatorId = null;
        Issued? issued = null;
        var committed = false;
        try
        {
            if (command.Control)
            {
                indicatorId = await tickets.StartIndicator(window.Info, expires, agentConsent != null, token);
                token.ThrowIfCancellationRequested();
                tickets.CheckExpiry(choices);
                if (!Same(Resolve(identity.Id), window))
                    throw Refusal.Changed();
            }
            var grant = new Grant(window.Target, command.Control, LocalBinding: relay?.Binding, IndicatorId: indicatorId,
                // Not from one again, so that a number left over from an earlier authorization does not fit this one.
                Revision: Random.Shared.Next(1, 100) * 100, UserInitiated: command.UserInitiated);
            tickets.RequireActive(grant);
            token.ThrowIfCancellationRequested();
            issued = tickets.Issue(grant, TicketStore.GrantSeconds, expires);
            var access = command.Control ? "control" : "read";
            var exposed = Expose(issued);
            tickets.RequireActive(grant);
            token.ThrowIfCancellationRequested();
            committed = true;
            return (new Granted(true, relay == null ? null : false, exposed, access, issued.ExpiresUtc), issued.Token);
        }
        finally
        {
            if (!committed)
            {
                if (issued == null)
                    tickets.StopIndicator(indicatorId);
                else
                    tickets.Revoke(issued.Token);
            }
        }
    }

    private sealed record Granted(bool Ok, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Reused,
        string? Grant, string Access, DateTimeOffset ExpiresUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? After = null);

    private object Revoke(string grant)
    {
        tickets.Revoke(grant);
        return new { ok = true, revoked = true };
    }

    private async Task<object> Apps()
    {
        var apps = await desktop.Apps();
        var choices = new AppChoices(apps.Select(a => a.Identity).ToArray());
        var issued = apps.Count == 0 ? null : tickets.Issue(choices, 120);
        return new
        {
            ok = true,
            apps = apps.Select(a => new { a.Identity.Id, a.Name }),
            ticket = Expose(issued),
            expiresUtc = issued?.ExpiresUtc
        };
    }

    private async Task<object> Launch(Command command, CancellationToken token)
    {
        var choices = tickets.Read<AppChoices>(command.Token, consume: true);
        var selected = choices.Value.Items.SingleOrDefault(a => a.Id == command.Text) ?? throw Refusal.SelectionUnavailable();
        await Confirm(command, $"Agent 自行提出启动应用，需要你同意。\n\n仅启动以下已安装的 Windows 应用一次，不附带参数，不授予读取或控制权限：\n\n{selected.Id}\n\n继续启动？",
            consent => consent.ConfirmLaunchAsync(selected.Id, token), token);
        var app = (await desktop.Apps()).SingleOrDefault(a => a.Identity == selected) ?? throw Refusal.Changed();
        tickets.CheckExpiry(choices);
        token.ThrowIfCancellationRequested();
        if (!await app.Launch())
            throw new Refusal("launch_failed", "Windows did not confirm the application launch.");
        return new { ok = true, launched = selected.Id };
    }

    private sealed record Sample(LiveWindow Window, InputState Input, Tree Tree, Frame? Frame);

    private static bool Same(LiveWindow a, LiveWindow b) => a.Target == b.Target && LiveWindow.SamePlace(a.Info, b.Info);

    // Reading never conflicts with the user. Input must not mix with a held button, modifier or open menu.
    private static void CheckInput(InputState? expected, InputState current, bool acting)
    {
        if (acting && current.Busy)
            throw Refusal.Busy("input_held");
        if (expected != null && current with { Busy = expected.Busy } != expected)
            throw Refusal.Changed();
    }

    private const int StillMs = 1000, StillWaitMs = 12000;

    // Wait for a pause in the user's own typing and mouse movements.
    private async Task UntilStill(Grant grant, bool restored, CancellationToken token)
    {
        for (var waited = 0; ; waited += 100)
        {
            tickets.RequireActive(grant);
            if (desktop.IdleMs >= StillMs)
                return;
            if (waited >= StillWaitMs)
                throw new Refusal("activation_denied", "The user is typing or moving the mouse in another window, so this one was not brought forward. " +
                    "Control is still active. Observe again a little later and activate again.", "user_active") { Restored = restored, Foreground = false };
            await desktop.Pause(100, token);
        }
    }

    // Give way until the user lets go of buttons and modifiers. A moving mouse does not hold anything up.
    private async Task YieldToUser(Grant grant, CancellationToken token)
    {
        var held = true;
        for (var waited = 0; waited < 3000 && (held = desktop.State(grant.Target).Busy); waited += 50)
            await Task.Delay(50, token);
        // Esc or expiry during the wait outranks "busy".
        tickets.RequireActive(grant);
        if (held)
            throw Refusal.Busy("input_held");
    }

    // Controls may come and go while the list is read. Try again before giving up.
    private Tree Inspect(LiveWindow window)
    {
        for (var attempt = 1; ; attempt++)
            try
            {
                return desktop.Inspect(window);
            }
            catch (Exception ex) when (attempt < 4 && (ex is ElementNotAvailableException || ex is Refusal { Reason: "changed" }))
            {
                Thread.Sleep(30);
            }
    }

    private void EnsureCurrent(string key, Grant grant, LiveWindow window, InputState input, CancellationToken token,
        bool acting = false, bool dragging = false)
    {
        token.ThrowIfCancellationRequested();
        if (tickets.Read<Grant>(key).Value != grant)
            throw Refusal.ObservationUnavailable();
        var live = Resolve(window.Info.Id);
        if (live.Target != window.Target)
            throw Refusal.IdentityChanged();
        if (!Same(live, window))
            throw Refusal.Changed();
        // The indicator probe can take a while. Look at the user's input last, right before anything is sent.
        tickets.RequireActive(grant);
        CheckInput(input, desktop.State(window.Target, dragging), acting);
        token.ThrowIfCancellationRequested();
    }

    // For an action this checks the window and the input state. Its own target is checked separately.
    private async Task<Sample> SampleWindow(string key, Grant grant, bool needsFrame, Observation? previous,
        CancellationToken token)
    {
        var window = Resolve(grant.Target.Owner.Id);
        if (window.Target != grant.Target)
            throw Refusal.IdentityChanged();
        var input = desktop.State(grant.Target);
        CheckInput(previous?.Input, input, acting: previous != null);
        input = input with { Busy = false };
        if (previous != null && !LiveWindow.SamePlace(previous.Window, window.Info))
            throw Refusal.Changed();

        var tree = window.Info.Minimized ? new Tree([], false) : Inspect(window);
        if (previous != null && tree.Truncated)
            throw Refusal.Changed();
        Frame? frame = null;
        if (needsFrame)
        {
            if (window.Info.Minimized)
                throw new Refusal("no_frame", "Minimized. Observe without screenshot or OCR first. Restore explicitly with control, then observe again.",
                    "window_minimized");
            if (tree.Truncated || tree.Controls.Count == 0)
                throw new Refusal("no_frame", "A complete, safe control tree is required for capture.", "incomplete_tree");
            EnsureCurrent(key, grant, window, input, token);
            try
            {
                frame = await desktop.Capture(window.Info, token);
            }
            catch (InvalidOperationException) when (Resolve(window.Info.Id) is var live && live.Target == window.Target && !Same(live, window))
            {
                // The user moved, resized or minimized the window during capture.
                throw Refusal.Changed();
            }
            EnsureCurrent(key, grant, window, input, token);
            // Nothing sensitive may have appeared in the picture. Keep the newer list, which other changes may have altered.
            tree = Inspect(window);
            if (tree.Truncated)
                throw Refusal.Changed();
        }
        EnsureCurrent(key, grant, window, input, token);
        return new Sample(window, input, tree, frame);
    }

    private async Task<object> Recognize(string key, Sample sample, Grant grant, CancellationToken token)
    {
        var frame = sample.Frame ?? throw Refusal.Changed();
        OcrPage page;
        try
        {
            page = await desktop.ReadText(frame, token);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException)
        {
            throw new Refusal("unavailable", "Local Windows OCR is unavailable or cannot process this frame. No text or image was returned.",
                "ocr_unavailable");
        }
        EnsureCurrent(key, grant, sample.Window, sample.Input, token);
        // Nothing sensitive may have appeared meanwhile. The rest of the page may change.
        if (Inspect(sample.Window).Truncated)
            throw Refusal.Changed();
        var safe = Policy.CheckOcr(page, frame);
        EnsureCurrent(key, grant, sample.Window, sample.Input, token);
        return new
        {
            safe.Language, safe.Lines, safe.Truncated,
            coordinates = "png-relative-physical-pixels",
            frame = new { frame.X, frame.Y, frame.Width, frame.Height }
        };
    }

    private async Task<object> Observe(Command command, CancellationToken token)
    {
        var grant = tickets.BeginObservation(command.Token);
        var sample = await SampleWindow(command.Token, grant.Value, command.Screenshot || command.Ocr, null, token);
        var ocr = command.Ocr ? await Recognize(command.Token, sample, grant.Value, token) : null;
        var info = sample.Window.Info;
        var tree = sample.Tree;
        var focused = tree.Focused;
        var stamp = new Observation(command.Token, grant.Value.Revision, info, sample.Input,
            tree.Controls.ToDictionary(c => c.View.Id, Seen.Of), sample.Frame == null ? null : FrameStamp.Of(sample.Frame),
            OcrOnly: command.Ocr && !command.Screenshot);
        Issued? issued = null;
        string? path = null;
        var committed = false;
        try
        {
            if (grant.Value.Control && !tree.Truncated && (info.Minimized || tree.Controls.Count > 0))
                issued = tickets.Issue(stamp, 45, grant.ExpiresUtc);
            if (command.Screenshot && sample.Frame != null)
                path = tickets.SaveFrame(command.Token, sample.Frame.Png);
            var image = path != null && sample.Frame is { } frame
                ? new { path, frame.X, frame.Y, frame.Width, frame.Height }
                : null;
            var result = new
            {
                ok = true,
                window = new { info.Id, info.Pid, info.App, title = Policy.Label(info.Title), info.X, info.Y, info.Width, info.Height, info.Minimized },
                foreground = sample.Input.Foreground == info.Id,
                next = info.Minimized ? (issued == null ? "user_restore" : "restore") : null,
                focused,
                tree.Truncated,
                elements = tree.Useful().ToArray(),
                screenshot = image,
                ocr,
                observation = Expose(issued, grant.Value.Revision),
                revision = issued == null ? (int?)null : grant.Value.Revision,
                expiresUtc = issued?.ExpiresUtc
            };
            EnsureCurrent(command.Token, grant.Value, sample.Window, sample.Input, token);
            committed = true;
            return result;
        }
        finally
        {
            if (!committed)
            {
                if (path != null)
                    File.Delete(path);
                if (issued != null)
                    tickets.DiscardObservation(issued.Token);
            }
        }
    }

    private async Task<Acted> ChangePlacement(string name, Saved<Observation> receipt, Grant grant,
        Sample sample, CancellationToken token)
    {
        var window = sample.Window;
        var input = sample.Input;
        var id = window.Info.Id;
        var restored = window.Info.Minimized;
        void Validate()
        {
            EnsureCurrent(receipt.Value.Grant, grant, window, input, token);
            tickets.CheckExpiry(receipt);
            token.ThrowIfCancellationRequested();
        }

        // moved: the user was given time and may have gone to another window meanwhile.
        void VerifyTransition(WindowInfo expected, bool moved = false)
        {
            token.ThrowIfCancellationRequested();
            var live = Resolve(id);
            if (live.Target != grant.Target)
                throw Refusal.IdentityChanged();
            if (!LiveWindow.SamePlace(live.Info, expected) || live.Info.Minimized)
                throw Refusal.Changed();
            var current = desktop.State(live.Target) with { Busy = false };
            // Only the explicitly requested window may have become foreground.
            if (!moved && current.Foreground != id && current != input)
                throw Refusal.Changed();
            window = live;
            input = current;
            Validate();
        }

        Validate();
        if (restored)
        {
            WindowInfo result;
            try
            {
                result = await desktop.Restore(window.Info, token);
            }
            catch (InvalidOperationException)
            {
                // The user restored or moved it first.
                if (Resolve(id) is var live && live.Target == window.Target && live != window)
                    throw Refusal.Changed();
                throw new Refusal("unavailable", "Windows did not confirm restoration. Verify the result; do not retry.", "restore_unconfirmed");
            }
            VerifyTransition(result);
        }
        if (name == "activate" && input.Foreground != id)
        {
            if (restored)
            {
                // The minimized observation had no controls. Check the now-visible surface before activation.
                var tree = Inspect(window);
                if (tree.Truncated || tree.Controls.Count == 0)
                    throw Refusal.Protected(Protection.IncompleteTree);
                Validate();
            }
            if (grant.UserInitiated)
            {
                // What the user is typing elsewhere must not end up in this window.
                await UntilStill(grant, restored, token);
                VerifyTransition(window.Info, moved: true);
                if (input.Foreground == id)
                    return new Acted(name, Restored: restored, Foreground: true);
            }
            var accepted = await desktop.RequestForeground(window.Info, grant.UserInitiated, token);
            VerifyTransition(window.Info);
            if (!accepted || input.Foreground != id)
                throw new Refusal("activation_denied", restored
                    ? "Restored, but Windows did not confirm foreground activation. The user may be working elsewhere. Do not force it."
                    : "The window was not minimized. Windows did not confirm foreground activation. The user may be working elsewhere. Do not force it.",
                    "foreground_denied") { Restored = restored, Foreground = input.Foreground == id };
        }
        return new Acted(name, Restored: restored, Foreground: input.Foreground == id);
    }

    // What an action answers. After is the observation that followed it, or why there is none.
    private sealed record Acted(string Dispatched,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Segments = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Restored = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Foreground = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Done = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Total = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Stopped = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Reacted = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Settled = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? After = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ObserveAgain = null)
    {
        [JsonPropertyOrder(-1)]
        public bool Ok => true;
    }

    private async Task<object> RunOne(Command command, Saved<Observation> receipt, CancellationToken token)
    {
        sent = false;
        var acted = await Act(command, receipt, token);
        return await Finish(acted, receipt.Value.Grant, command.Then, 1, token);
    }

    private async Task<Acted> Finish(Acted acted, string key, string then, int done, CancellationToken token)
    {
        if (then == "none")
            return acted with { ObserveAgain = true };
        try
        {
            var rest = new Rest();
            var after = await After(key, then, rest, token);
            return acted with { After = after, Reacted = rest.Reacted, Settled = rest.Settled, ObserveAgain = after is Failure { Error: not "closed" } ? true : null };
        }
        catch (Exception ex) when (Program.ToRefusal(ex) is var refusal)
        {
            // Esc, a timeout or a lost grant. Say what had been done before passing it on.
            throw new Refusal(refusal.Code, refusal.Message, refusal.Reason) { Done = done };
        }
    }

    private sealed class Rest
    {
        internal bool? Reacted, Settled;
        // The first reading after the action, before the user can have changed much.
        internal Sample? First;
    }

    // Wait until the window has come to rest, then observe it like the observe command does.
    private async Task<object> After(string key, string then, Rest? rest, CancellationToken token)
    {
        try
        {
            if (rest != null)
                await Settle(key, rest, token);
            for (var attempt = 1; ; attempt++)
                try
                {
                    return await Observe(new Command("observe", key, Screenshot: then == "screenshot"), token);
                }
                catch (Exception ex) when (attempt < 6 && Program.ToRefusal(ex) is { Code: "changed", Reason: not "window_identity_changed" })
                {
                    await desktop.Pause(100, token);
                }
        }
        catch (Exception ex) when (Cause(ex, key) is { Code: not ("interrupted" or "invalid_ticket" or "internal_error") } refusal)
        {
            // The action itself went through, so this does not make it a failure. It ends control all the same.
            if (EndsControl(refusal))
                tickets.StopGrant(key);
            return Program.Describe(refusal);
        }
    }

    private const int ReactionMs = 600, RestMs = 1500;

    // Compare readings until two in a row are the same. Right after an action nothing may have happened yet.
    private async Task<Sample?> Settle(string key, Rest rest, CancellationToken token)
    {
        var started = Environment.TickCount64;
        var old = before?.Look;
        string? last = null;
        Sample? sample = null;
        for (var pause = 80; ; pause = 100)
        {
            await desktop.Pause(pause, token);
            var at = Environment.TickCount64;
            try
            {
                sample = await SampleWindow(key, tickets.Read<Grant>(key).Value, false, null, token);
            }
            catch (Exception ex) when (Program.ToRefusal(ex) is { Code: "changed", Reason: "changed" })
            {
                (sample, last) = (null, null);
            }
            var now = Environment.TickCount64;
            var look = sample?.Tree.Look;
            rest.First ??= sample;
            // A reading that failed says nothing about what the action did.
            rest.Reacted = old == null ? null : rest.Reacted == true || look != null && look != old;
            // Reading a slow application takes so long that a second reading is not worth it. Then nothing is said about rest.
            if (look != null && (look == last || now - at > 300) && (rest.Reacted != false || now - started >= ReactionMs || !desktop.Live))
            {
                rest.Settled = look == last ? true : null;
                return sample;
            }
            if (now - started >= RestMs)
            {
                rest.Settled = false;
                return sample;
            }
            last = look;
        }
    }

    private async Task<object> RunSteps(Command command, Saved<Observation> receipt, CancellationToken token)
    {
        var key = receipt.Value.Grant;
        var original = receipt.Value;
        var steps = command.Steps!;
        // What every control should hold: as the agent saw it, or as an earlier step of this call left it.
        var expected = new Dictionary<string, Seen>();
        foreach (var seen in original.Controls.Values)
            expected.TryAdd(seen.Same, seen);
        void Meet(Sample? sample)
        {
            foreach (var control in sample?.Tree.Controls ?? [])
                expected.TryAdd(control.Same, Seen.Of(control));
        }
        Sample? current = null;
        var done = 0;
        object? stopped = null;
        async Task<Sample> Look()
        {
            for (var attempt = 1; ; attempt++)
                try
                {
                    return await SampleWindow(key, tickets.Read<Grant>(key).Value, false, null, token);
                }
                catch (Exception ex) when (attempt < 6 && Program.ToRefusal(ex) is { Code: "changed", Reason: "changed" })
                {
                    await desktop.Pause(100, token);
                }
        }

        foreach (var step in steps)
        {
            token.ThrowIfCancellationRequested();
            sent = false;
            try
            {
                if (tickets.Read<Grant>(key).Value.Revision != original.Revision)
                    throw Refusal.ObservationUnavailable();
                if (step.Command.Name == "wait")
                {
                    current = await WaitFor(step, key, Look, token);
                    // What was waited for has happened already, so nothing more is expected.
                    before = null;
                    Meet(current);
                    done++;
                    continue;
                }
                Control? target = null;
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        current ??= await Look();
                        var aimed = target;
                        (current, target) = await Locate(step, current, original, Look, token);
                        // The cursor may have been over the first one already. Do not go on to another of the same name.
                        if (aimed != null && aimed.Same != target.Same && !(aimed.View.Role == target.View.Role &&
                            aimed.View.Name == target.View.Name && Seen.Close(aimed.View.Bounds, target.View.Bounds)))
                            throw Refusal.TargetChanged();
                        Meet(current);
                        Policy.CheckStep(step.Command, target, expected[target.Same]);
                        if (steps.Count > 1 && Policy.NeedsOwnCall(step.Command.Name, step.Command.Text, target, current.Tree))
                            throw Refusal.NeedsOwnCall();
                        var now = tickets.Now;
                        var seen = new Observation(key, original.Revision, current.Window.Info, current.Input,
                            current.Tree.Controls.ToDictionary(c => c.View.Id, Seen.Of), null);
                        await Act(step.Command with { Element = target.View.Id }, new Saved<Observation>(now, now.AddSeconds(45), seen), token);
                        break;
                    }
                    catch (Exception ex) when (!sent && attempt < 3 && Program.ToRefusal(ex) is { Code: "changed", Reason: "changed" })
                    {
                        // Nothing was sent. Look again; the checks above decide whether it is still the same target.
                        await desktop.Pause(150, token);
                        current = null;
                    }
                }
                done++;
                sent = false;
                if (done == steps.Count)
                    break;
                var rest = new Rest();
                current = await Settle(key, rest, token);
                if (rest.First?.Tree.Controls.FirstOrDefault(c => c.Same == target!.Same) is { } left)
                    expected[left.Same] = Seen.Of(left) with { Content = Policy.Edits(step.Command) ? left.ContentHash : expected[left.Same].Content };
                Meet(rest.First);
            }
            catch (Exception ex) when (Cause(ex, key) is var refusal)
            {
                // Something was sent although the step did not finish: count it as neither done nor untouched.
                if (EndsControl(refusal) || refusal.Code is "interrupted" or "invalid_ticket")
                    throw new Refusal(refusal.Code, refusal.Message, refusal.Reason) { Done = done };
                stopped = new { step = done + 1, error = refusal.Code, reason = refusal.Reason, message = refusal.Message, partly = sent };
                before = sent ? before : null;
                break;
            }
        }
        return await Finish(new Acted("steps", Done: done, Total: steps.Count, Stopped: stopped), key, command.Then, done, token);
    }

    private const int AppearMs = 2500;

    private async Task<Sample> WaitFor(Step step, string key, Func<Task<Sample>> look, CancellationToken token)
    {
        var until = Environment.TickCount64 + step.WaitMs;
        if (step.Name == null)
        {
            // In slices, so Esc and the end of the grant are noticed.
            for (var left = step.WaitMs; left > 0; left -= 200)
            {
                await desktop.Pause(Math.Min(left, 200), token);
                tickets.Read<Grant>(key);
            }
            return await look();
        }
        while (true)
        {
            var sample = await look();
            // A list cut short does not prove that something is gone.
            if (Named(step, sample.Tree).Count > 0 ? !step.Gone : step.Gone && !sample.Tree.Truncated)
                return sample;
            if (Environment.TickCount64 >= until || !desktop.Live)
                throw step.Gone ? Refusal.StillThere() : Refusal.NotFound();
            await desktop.Pause((int)Math.Clamp(until - Environment.TickCount64, 1, 150), token);
        }
    }

    private static List<Control> Named(Step step, Tree tree)
    {
        var found = tree.Controls.Where(c => c.View.Name.Trim() == step.Name!.Trim() && (step.Role == null || c.View.Role == step.Role) &&
            !c.View.Offscreen && c.View.Bounds != null && (!c.InMenu || c.View.Role == "MenuItem")).ToList();
        if (found.Count < 2)
            return found;
        // A button and the text inside it have the same name. Of those within each other, prefer what can be used, then the
        // innermost. Two that are not within each other are two different things, even if only one says it can be used.
        var parents = tree.Controls.ToDictionary(c => c.View.Id, c => c.View.Parent);
        bool Within(Control inner, Control outer)
        {
            var at = parents.GetValueOrDefault(inner.View.Id);
            while (at != 0 && at != outer.View.Id)
                at = parents.GetValueOrDefault(at);
            return at != 0;
        }
        var best = found.Where(c => !found.Any(o => Within(o, c) ? o.Usable || !c.Usable : Within(c, o) && o.Usable && !c.Usable)).ToList();
        // The label beside a field or a box is no other choice.
        return best.Where(c => c.Writable || c.View.Click == "toggle" || c.View.Role == "RadioButton").ToList() is [var field] &&
            best.All(c => c == field || c is { Usable: false, View.Role: "Text" }) ? [field] : best;
    }

    private async Task<(Sample, Control)> Locate(Step step, Sample current, Observation original, Func<Task<Sample>> look, CancellationToken token)
    {
        if (step.Name == null)
        {
            var known = original.Controls.GetValueOrDefault(step.Command.Element) ?? throw Refusal.Changed();
            var same = current.Tree.Controls.Where(c => c.Same == known.Same).Take(2).ToArray();
            return same.Length == 1 ? (current, same[0]) : throw Refusal.Changed();
        }
        var until = Environment.TickCount64 + AppearMs;
        while (true)
        {
            var found = Named(step, current.Tree);
            if (found.Count == 1)
                return (current, found[0]);
            if (found.Count > 1)
                throw Refusal.Ambiguous();
            if (Environment.TickCount64 >= until || !desktop.Live)
                throw Refusal.NotFound();
            await desktop.Pause(150, token);
            current = await look();
        }
    }

    private async Task<Acted> Act(Command command, Saved<Observation> receipt, CancellationToken token)
    {
        var prior = receipt.Value;
        var grant = tickets.Read<Grant>(prior.Grant).Value;
        if (grant.Revision != prior.Revision)
            throw Refusal.ObservationUnavailable();
        if (!grant.Control)
            throw Refusal.Protected(Protection.ControlRequired);
        await YieldToUser(grant, token);
        var picture = prior.OcrOnly ? null : prior.Frame;
        // Only a press at coordinates depends on what the picture showed there. Other actions name a control or press nothing.
        var pressesPicture = picture != null && command.Element == 0 && command.Name is "click-at" or "drag";
        Task<Sample> Look() => SampleWindow(prior.Grant, grant, pressesPicture, prior, token);
        ActionPlan Plan(Sample seen, Func<Control, bool> isTarget)
        {
            // Create also refuses a window that is minimized or in the background, which lists no controls.
            if (command.Element == 0 || seen.Window.Info.Minimized || seen.Input.Foreground != seen.Window.Info.Id)
                return ActionPlan.Create(command, seen.Window, seen.Input, seen.Tree, picture);
            // The page may have added or removed other controls, so look for the observed one instead of trusting its number.
            var found = seen.Tree.Controls.Where(isTarget).Take(2).ToArray();
            return found.Length == 1
                ? ActionPlan.Create(command with { Element = found[0].View.Id }, seen.Window, seen.Input, seen.Tree, picture)
                : throw Refusal.Changed();
        }
        bool Observed(Control control) => prior.Controls.GetValueOrDefault(command.Element)?.Is(control) == true;
        bool Unchanged(Sample seen, Pixel? point) => point is not { } p || seen.Frame is { } frame && picture!.Matches(FrameStamp.Of(frame), p);

        // Hovering often recolours a button. That is fine as long as it is still the same button.
        bool StillThere(Sample seen, ActionPlan aimed, Func<Control, bool> known) => aimed.From is { } point &&
            seen.Tree.Owner(point) is { Usable: true } owner && known(owner) && desktop.HitTest(aimed with { Element = owner, To = null });
        // The user's cursor may have passed over the target since the picture was taken. Only a name makes sure what the button is.
        bool Known(Control control) => control.View.Name.Length > 0 && prior.Controls.Values.Any(c => c.Is(control));

        var sample = await Look();
        var plan = Plan(sample, Observed);
        if (command.Name is "restore" or "activate")
            return await ChangePlacement(command.Name, receipt, grant, sample, token);
        void Validate(InputState expected, bool dragging)
        {
            EnsureCurrent(prior.Grant, grant, sample.Window, expected, token, acting: true, dragging);
            tickets.CheckExpiry(receipt);
            token.ThrowIfCancellationRequested();
        }

        if (plan.UsesPointer)
        {
            var random = motionRandom ?? Random.Shared;
            if (command.Name == "move-random")
            {
                new PointerGesture(desktop, plan, sample.Input, Validate, token).MoveRandom(random);
                sent = true;
                return new Acted(command.Name, command.Segments);
            }
            // One point for the whole action, also when it has to set off again.
            plan = plan.Aim(sample.Tree, desktop.HitTest, random);
            // If the user presses a key or button on the way, wait until it is released and set off again.
            var patience = Environment.TickCount64 + 6000;
            while (true)
            {
                if (pressesPicture && !((Unchanged(sample, plan.From) || StillThere(sample, plan, Known)) && Unchanged(sample, plan.To)))
                    throw Refusal.Changed();
                var gesture = new PointerGesture(desktop, plan, sample.Input, Validate, token);
                try
                {
                    gesture.Approach(random);
                    var hovered = await Look();
                    var current = Plan(hovered, Seen.Of(plan.Element ?? sample.Tree.Controls[0]).Is) with { From = plan.From };
                    if (current.Element is { View.Bounds: var area } && area?.Contains(plan.From!.Value) != true || current.Covered(hovered.Tree))
                        throw Refusal.Changed();
                    if (pressesPicture)
                    {
                        var before = sample.Tree.Owner(plan.From!.Value);
                        if (before?.Runtime != hovered.Tree.Owner(plan.From.Value)?.Runtime ||
                            !Unchanged(hovered, plan.From) && !(before != null && StillThere(hovered, current, Seen.Of(before).Is)))
                            throw Refusal.Changed();
                    }
                    before = hovered.Tree;
                    try
                    {
                        gesture.Complete(current);
                    }
                    finally
                    {
                        sent |= gesture.Dispatched;
                    }
                    break;
                }
                catch (Refusal refusal) when (refusal.Reason == "input_held" && !gesture.Dispatched && Environment.TickCount64 < patience)
                {
                    await YieldToUser(grant, token);
                    // The user may have changed the target meanwhile, so compare it with the original observation again.
                    sample = await Look();
                    plan = Plan(sample, Observed) with { From = plan.From };
                }
            }
        }
        else
        {
            void Ready()
            {
                if (plan.From != null && !desktop.HitTest(plan))
                    throw Refusal.Obscured();
                Validate(sample.Input, false);
                before = sample.Tree;
                sent = true;
            }

            // Typing changes the page and often the title, so between keys check only who receives them.
            void StillReceiving()
            {
                token.ThrowIfCancellationRequested();
                if (tickets.Read<Grant>(prior.Grant).Value != grant)
                    throw Refusal.ObservationUnavailable();
                if (Resolve(grant.Target.Owner.Id).Target != grant.Target)
                    throw Refusal.IdentityChanged();
                if (!desktop.HasFocus(plan))
                    throw Refusal.Changed();
                tickets.RequireActive(grant);
                CheckInput(sample.Input, desktop.State(grant.Target), acting: true);
            }

            if (command.Name is "key" or "type")
                desktop.Press(plan, Ready, StillReceiving, motionRandom ?? Random.Shared, token);
            else
                desktop.Perform(plan, Ready);
        }
        return new Acted(command.Name);
    }
}
