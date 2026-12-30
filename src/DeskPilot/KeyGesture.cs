namespace DeskPilot;

// Modifiers go down first and come up last. Press ends with the key that is held; Release lets go of it.
internal sealed record KeyStroke(NativeInput.Input[] Modifiers, NativeInput.Input[] Press, NativeInput.Input[] Release);

internal sealed class KeyGesture(IPointer device, IReadOnlyList<KeyStroke> strokes, Random random, CancellationToken token)
{
    internal const int MouseHoldMs = 100, KeyHoldMs = 150;

    // A normal spread around the centre, never more than a third away from it.
    internal static int Around(Random random, int center)
    {
        return (int)Math.Round(center * (1 + Math.Clamp(PointerPath.Normal(random) * 0.14, -1.0 / 3, 1.0 / 3)));
    }

    internal void Run(Action revalidate, Action guard)
    {
        for (var i = 0; i < strokes.Count; i++)
        {
            if (i == 0)
                revalidate();
            else
            {
                Wait(random.Next(20, 71), false);
                try
                {
                    guard();
                }
                catch (Refusal refusal) when (refusal.Code is "busy" or "changed" && refusal.Reason != "window_identity_changed")
                {
                    throw new Refusal("changed", $"Typed {i} of {strokes.Count} characters, then the focus, window or user input changed. " +
                        "Control is still active. Observe again and check the text before continuing.", "partly_typed");
                }
            }
            Press(strokes[i]);
        }
    }

    private void Press(KeyStroke stroke)
    {
        var held = new Stack<NativeInput.Input[]>();
        var chord = stroke.Modifiers.Length > 0;
        try
        {
            foreach (var modifier in stroke.Modifiers)
            {
                held.Push([NativeInput.Released(modifier)]);
                device.Send(modifier);
                Wait(random.Next(20, 51), true);
            }
            held.Push(stroke.Release);
            foreach (var input in stroke.Press)
                device.Send(input);
            Wait(Around(random, KeyHoldMs), chord);
            if (chord)
            {
                Release(held.Pop());
                Wait(random.Next(12, 36), true);
            }
        }
        finally
        {
            // Always let go, whatever happened, and try every key even if Windows refuses one.
            Refusal? failed = null;
            while (held.TryPop(out var inputs))
                try
                {
                    Release(inputs);
                }
                catch (Refusal refusal)
                {
                    failed = refusal;
                }
            if (failed != null)
                throw failed;
        }
    }

    private void Release(NativeInput.Input[] inputs)
    {
        foreach (var input in inputs)
            device.Send(input);
    }

    private void Wait(int milliseconds, bool chord)
    {
        var end = device.Milliseconds + milliseconds;
        while (device.Milliseconds < end)
        {
            device.WaitUntil(Math.Min(end, device.Milliseconds + 10), token);
            // The Esc hotkey does not fire while Ctrl or Shift is down, so look for the key itself.
            if (chord && device.EscapeDown)
                throw Refusal.ControlStopped();
        }
    }
}
