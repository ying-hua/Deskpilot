namespace DeskPilot;

internal sealed class PointerGesture
{
    private readonly IDesktop desktop;
    private readonly IPointer pointer;
    private readonly ActionPlan plan;
    private readonly Bounds screen, window;
    private readonly Action<InputState, bool> revalidate;
    private readonly CancellationToken token;
    private Pixel position;
    private IReadOnlyList<Waypoint>? drag;
    private long? deadline;
    // The user may have left the cursor elsewhere. Until it arrives it only passes over other windows, with no button.
    private bool entering;
    private int hold = KeyGesture.MouseHoldMs;
    private Random random = Random.Shared;

    private readonly InputState input;
    // After this point a repeat could duplicate an effect.
    internal bool Dispatched { get; private set; }

    internal PointerGesture(IDesktop desktop, ActionPlan plan, InputState input, Action<InputState, bool> revalidate,
        CancellationToken token)
    {
        this.desktop = desktop;
        this.plan = plan;
        this.revalidate = revalidate;
        this.token = token;
        this.input = input;
        pointer = desktop.Pointer;
        screen = pointer.Screen;
        position = pointer.Position;
        var info = plan.Window.Info;
        window = new Bounds(info.X, info.Y, info.Width, info.Height);
        if (screen.Width is <= 0 or > 65536 || screen.Height is <= 0 or > 65536)
            throw PointerPath.Unsafe();
    }

    private bool Allowed(Pixel p)
    {
        token.ThrowIfCancellationRequested();
        if (deadline is { } limit && pointer.Milliseconds >= limit)
            throw new Refusal("time_limit", "The random movement time limit was reached. Control is still active.");
        if (entering)
            return screen.Contains(p);
        // A menu may reach past the window's edge. Only an action on one of its items may pass over it.
        return screen.Contains(p) && (plan.InMenu || window.Contains(p)) && desktop.Visible(plan.Window.Target, p, plan.InMenu);
    }

    private void Guard(bool dragging = false)
    {
        revalidate(input, dragging);
        if (pointer.Screen != screen)
            throw Refusal.Changed();
        if (!Allowed(position))
            throw PointerPath.Unsafe();
    }

    // The user may be moving the mouse at the same time. The action has priority and puts the cursor back.
    private void Hold()
    {
        for (var attempt = 0; pointer.Position != position; attempt++)
        {
            if (attempt == 8)
                throw Refusal.Busy("pointer_moved");
            pointer.Send(NativeInput.MoveTo(position, screen));
        }
    }

    // Looking at the window again takes a moment, in which the user may have carried the cursor away.
    private void Return()
    {
        var actual = pointer.Position;
        if (Math.Max(Math.Abs(actual.X - position.X), Math.Abs(actual.Y - position.Y)) > 40 &&
            PointerPath.TryPlan(actual, position, screen.Contains, random, null) is { } route)
        {
            entering = true;
            position = actual;
            Follow(route, false);
            entering = false;
        }
        Hold();
    }

    private void Confirm(ActionPlan target, bool dragging = false)
    {
        Hold();
        Guard(dragging);
        if (position != target.From || !desktop.HitTest(target))
            throw Refusal.Obscured();
        Guard(dragging);
    }

    internal void MoveRandom(Random random)
    {
        deadline = pointer.Milliseconds + RandomMotion.LimitMs;
        Guard();
        var routes = RandomMotion.Plan(window, screen, position, plan.Command.Segments, Allowed, random);
        // Do not send even the first move unless every endpoint passes the same HWND/UIA checks.
        foreach (var route in routes)
        {
            Guard();
            if (!desktop.HitTest(plan with { From = route[^1].Position }))
                throw Refusal.Obscured();
        }
        foreach (var route in routes)
        {
            Guard();
            if (position != route[0].Position || !PointerPath.Clear(route, Allowed))
                throw PointerPath.Unsafe();
            Follow(route, false);
            Confirm(plan with { From = route[^1].Position });
            // Only to stop if something protected has appeared. The page may change under a moving cursor.
            desktop.Inspect(plan.Window);
            Guard();
        }
    }

    internal void Approach(Random random)
    {
        this.random = random;
        hold = KeyGesture.Around(random, KeyGesture.MouseHoldMs);
        entering = !Allowed(position);
        Guard();
        if (plan.From is not { } destination || !desktop.HitTest(plan))
            throw Refusal.Obscured();
        var approach = PointerPath.Plan(position, destination, Allowed, random);
        if (plan.To is { } end)
        {
            var outside = entering;
            entering = false;
            drag = PointerPath.Plan(destination, end, Allowed, random);
            entering = outside;
        }
        Follow(approach, false);
        entering = false;
        Confirm(plan);
        for (var i = 0; i < 10; i++)
        {
            pointer.WaitUntil(pointer.Milliseconds + PointerPath.SampleMs, token);
            Hold();
            Guard();
        }
    }

    private void Follow(IReadOnlyList<Waypoint> route, bool dragging)
    {
        var started = pointer.Milliseconds;
        var sent = started;
        for (var i = 1; i < route.Count; i++)
        {
            var next = route[i];
            // Make up for a millisecond or two of checking, but after a longer delay shift the rest of the route
            // instead of sending several samples in a burst.
            var late = sent - started - route[i - 1].AtMs;
            if (late > PointerPath.SampleMs)
                started += late;
            pointer.WaitUntil(Math.Max(started + next.AtMs, sent + PointerPath.SampleMs - 2), token);
            Guard(dragging);
            if (!Allowed(route[^1].Position) || !PointerPath.Clear(position, next.Position, Allowed))
                throw PointerPath.Unsafe();
            pointer.Send(NativeInput.MoveTo(next.Position, screen));
            position = next.Position;
            sent = pointer.Milliseconds;
        }
        if (route.Count > 1)
            pointer.WaitUntil(sent + PointerPath.SampleMs, token);
    }

    internal void Complete(ActionPlan current)
    {
        if (current.Window.Target != plan.Window.Target || !LiveWindow.SamePlace(current.Window.Info, plan.Window.Info) ||
            current.Element?.Runtime != plan.Element?.Runtime || current.From != plan.From || current.To != plan.To ||
            current.Command with { Element = 0 } != plan.Command with { Element = 0 })
            throw Refusal.Changed();
        using var shield = pointer.TakeOver();
        Return();
        if (current.Command.Name == "click")
        {
            desktop.Perform(current, () =>
            {
                Confirm(current);
                Dispatched = true;
            });
            return;
        }
        if (drag != null && !PointerPath.Clear(drag, Allowed))
            throw PointerPath.Unsafe();
        Confirm(current);
        switch (current.Command.Name)
        {
            case "move" or "move-at":
                return;
            case "scroll":
                Dispatched = true;
                pointer.Send(NativeInput.Pointer(NativeInput.Wheel, wheel: checked(120 * current.Command.Ticks)), position);
                return;
            case "click-at" or "secondary" or "drag":
                Press(current);
                return;
            default:
                throw Refusal.Request();
        }
    }

    private void Press(ActionPlan current)
    {
        var right = current.Command.Name == "secondary";
        Dispatched = true;
        pointer.Send(NativeInput.Pointer(right ? NativeInput.RightDown : NativeInput.LeftDown), position);
        try
        {
            for (var end = pointer.Milliseconds + hold; pointer.Milliseconds < end;)
            {
                pointer.WaitUntil(Math.Min(end, pointer.Milliseconds + PointerPath.SampleMs), token);
                if (pointer.Position != position)
                    pointer.Send(NativeInput.MoveTo(position, screen));
            }
            if (drag != null)
            {
                Follow(drag, true);
                Confirm(current with { From = current.To, To = null }, dragging: true);
            }
        }
        finally
        {
            pointer.Send(NativeInput.Pointer(right ? NativeInput.RightUp : NativeInput.LeftUp), position);
        }
    }
}
