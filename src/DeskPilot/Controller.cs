using System.Windows.Automation;

namespace DeskPilot;

internal sealed class Controller(TicketStore tickets, IDesktop desktop, TicketStore.Relay? relay = null,
    Random? motionRandom = null, IAgentConsent? agentConsent = null)
{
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
                case "authorize": return await Authorize(command, token);
                case "observe":
                    activeGrant = command.Token;
                    return await Observe(command, token);
                case "revoke": return Revoke(command.Token);
                case "apps": return await Apps();
                case "launch": return await Launch(command, token);
                default:
                    var receipt = tickets.Read<Observation>(command.Token, consume: true);
                    activeGrant = receipt.Value.Grant;
                    return await Act(command, receipt, token);
            }
        }
        catch (Exception ex) when (EndsControl(Program.ToRefusal(ex)))
        {
            if ((activeGrant ?? relay?.ActiveKey) is { } key)
                tickets.StopGrant(key);
            throw;
        }
    }

    private static bool EndsControl(Refusal failure) =>
        failure.Reason == "window_identity_changed" ||
        (failure.Reason != "task_stopped" && failure.Code is "interrupted" or "protected" or "denied"
            or "input_incomplete" or "unavailable" or "internal_error");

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

    private async Task<object> Authorize(Command command, CancellationToken token)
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
            var grant = new Grant(window.Target, command.Control, LocalBinding: relay?.Binding, IndicatorId: indicatorId);
            tickets.RequireActive(grant);
            token.ThrowIfCancellationRequested();
            issued = tickets.Issue(grant, TicketStore.GrantSeconds, expires);
            var access = command.Control ? "control" : "read";
            var exposed = Expose(issued);
            tickets.RequireActive(grant);
            token.ThrowIfCancellationRequested();
            committed = true;
            if (relay == null)
                return new { ok = true, grant = exposed, access, issued.ExpiresUtc };
            return new { ok = true, reused = false, grant = exposed, access, issued.ExpiresUtc };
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

    private async Task<object> ChangePlacement(string name, Saved<Observation> receipt, Grant grant,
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

        void VerifyTransition(WindowInfo expected)
        {
            token.ThrowIfCancellationRequested();
            var live = Resolve(id);
            if (live.Target != grant.Target)
                throw Refusal.IdentityChanged();
            if (!LiveWindow.SamePlace(live.Info, expected) || live.Info.Minimized)
                throw Refusal.Changed();
            var current = desktop.State(live.Target) with { Busy = false };
            // Only the explicitly requested window may have become foreground.
            if (current.Foreground != id && current != input)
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
            var accepted = await desktop.RequestForeground(window.Info, token);
            VerifyTransition(window.Info);
            if (!accepted || input.Foreground != id)
                throw new Refusal("activation_denied", restored
                    ? "Restored, but Windows did not confirm foreground activation. The user may be working elsewhere. Do not force it."
                    : "The window was not minimized. Windows did not confirm foreground activation. The user may be working elsewhere. Do not force it.",
                    "foreground_denied") { Restored = restored, Foreground = input.Foreground == id };
        }
        return new { ok = true, dispatched = name, restored, foreground = input.Foreground == id, observeAgain = true };
    }

    private async Task<object> Act(Command command, Saved<Observation> receipt, CancellationToken token)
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
                return new { ok = true, dispatched = command.Name, command.Segments, observeAgain = true };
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
                    if (current.Element is { View.Bounds: var area } && area?.Contains(plan.From!.Value) != true)
                        throw Refusal.Changed();
                    if (pressesPicture)
                    {
                        var before = sample.Tree.Owner(plan.From!.Value);
                        if (before?.Runtime != hovered.Tree.Owner(plan.From.Value)?.Runtime ||
                            !Unchanged(hovered, plan.From) && !(before != null && StillThere(hovered, current, Seen.Of(before).Is)))
                            throw Refusal.Changed();
                    }
                    gesture.Complete(current);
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
        return new { ok = true, dispatched = command.Name, observeAgain = true };
    }
}
