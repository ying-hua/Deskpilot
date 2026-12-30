using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeskPilot;

internal sealed class NativeInput : IPointer, IDisposable
{
    private const ushort Shift = 0x10, Ctrl = 0x11;
    // A closed list. Nothing here switches windows, closes them, opens developer tools or reaches the system (Win, Alt, Esc).
    internal static readonly IReadOnlyDictionary<string, ushort[]> Keys = KnownKeys();

    private static Dictionary<string, ushort[]> KnownKeys()
    {
        var single = new Dictionary<string, ushort>
        {
            ["Backspace"] = 0x08, ["Tab"] = 0x09, ["Enter"] = 0x0D, ["Space"] = 0x20,
            ["PageUp"] = 0x21, ["PageDown"] = 0x22, ["End"] = 0x23, ["Home"] = 0x24, ["Left"] = 0x25,
            ["Up"] = 0x26, ["Right"] = 0x27, ["Down"] = 0x28, ["Delete"] = 0x2E
        };
        var keys = single.ToDictionary(k => k.Key, k => new[] { k.Value });
        foreach (var letter in "ACVXZYFS")
            keys["Ctrl+" + letter] = [Ctrl, letter];
        foreach (var letter in "VZ")
            keys["Ctrl+Shift+" + letter] = [Ctrl, Shift, letter];
        foreach (var name in new[] { "Enter", "Backspace", "Delete", "Home", "End", "Left", "Right", "Up", "Down" })
            keys["Ctrl+" + name] = [Ctrl, single[name]];
        foreach (var name in new[] { "Enter", "Tab", "Home", "End", "Left", "Right", "Up", "Down" })
            keys["Shift+" + name] = [Shift, single[name]];
        foreach (var name in new[] { "Home", "End", "Left", "Right" })
            keys["Ctrl+Shift+" + name] = [Ctrl, Shift, single[name]];
        return keys;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Input
    {
        internal uint Type;
        internal Data Events;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct Data
    {
        [FieldOffset(0)] internal Mouse Mouse;
        [FieldOffset(0)] internal Keyboard Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Mouse
    {
        internal int X, Y;
        internal uint Wheel, Flags, Time;
        internal nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Keyboard
    {
        internal ushort Vk, Scan;
        internal uint Flags, Time;
        internal nuint Extra;
    }

    private const uint Extended = 1, Up = 2, Unicode = 4;
    internal const uint Move = 1, LeftDown = 2, LeftUp = 4, RightDown = 8, RightUp = 16, Wheel = 0x0800;
    private const uint NoCoalesce = 0x2000, VirtualDesk = 0x4000, Absolute = 0x8000;

    private static Input Key(ushort vk, ushort scan, uint flags) => new()
    {
        Type = 1, Events = new Data { Keyboard = new Keyboard { Vk = vk, Scan = scan, Flags = flags } }
    };

    internal static Input Pointer(uint flags, int x = 0, int y = 0, int wheel = 0) => new()
    {
        Events = new Data { Mouse = new Mouse { X = x, Y = y, Wheel = unchecked((uint)wheel), Flags = flags, Extra = MouseShield.Tag } }
    };

    internal static int Normalize(int value, int origin, int size)
    {
        var offset = (long)value - origin;
        if (size is <= 0 or > 65536 || offset < 0 || offset >= size)
            throw Refusal.Changed();
        // Pick the centre of the pixel's 16-bit absolute-coordinate interval.
        var first = (offset * 65536 + size - 1) / size;
        var last = ((offset + 1) * 65536 - 1) / size;
        return (int)((first + last) / 2);
    }

    internal static Input MoveTo(Pixel point, Bounds screen) => Pointer(Move | NoCoalesce | VirtualDesk | Absolute,
        Normalize(point.X, screen.X, screen.Width), Normalize(point.Y, screen.Y, screen.Height));

    // Real keys carry their scan code, so applications can tell which physical key it was (event.code in a browser).
    private static Input Physical(ushort vk) =>
        Key(vk, (ushort)MapVirtualKeyW(vk, 0), vk is >= 0x21 and <= 0x2E ? Extended : 0);

    internal static Input Released(Input input)
    {
        input.Events.Keyboard.Flags |= Up;
        return input;
    }

    // keyFor names the key that types a character on the current layout, or null when only Unicode input is safe.
    internal static IReadOnlyList<KeyStroke> Strokes(Command command, Func<char, (ushort Vk, bool Shift)?> keyFor)
    {
        static KeyStroke Hold(Input[] modifiers, Input key) => new(modifiers, [key], [Released(key)]);
        if (command.Name == "key")
        {
            var keys = Keys[command.Text];
            return [Hold(keys[..^1].Select(Physical).ToArray(), Physical(keys[^1]))];
        }
        if (command.Name != "type")
            throw Refusal.Request();
        var strokes = new List<KeyStroke>();
        var text = command.Text;
        for (var i = 0; i < text.Length; i++)
        {
            if (keyFor(text[i]) is { } key)
                strokes.Add(Hold(key.Shift ? [Physical(Shift)] : [], Physical(key.Vk)));
            else if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                // SendInput takes UTF-16 code units. Keep both halves of one character together.
                Input high = Key(0, text[i], Unicode), low = Key(0, text[++i], Unicode);
                strokes.Add(new([], [high, Released(high), low], [Released(low)]));
            }
            else
                strokes.Add(Hold([], Key(0, text[i], Unicode)));
        }
        return strokes;
    }

    private static void Inject(Input[] inputs)
    {
        if (inputs.Length == 0 || SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new Refusal("input_incomplete", "Windows may have accepted part of the input. Stop and check manually.");
    }

    private readonly Stopwatch clock = Stopwatch.StartNew();
    // Not closed in Dispose: after a timeout the worker may still be waiting on it.
    private readonly EventWaitHandle timer = PreciseTimer();
    private readonly Lock gate = new();
    private uint pendingRelease;
    private readonly List<Input> heldKeys = [];
    private bool disposed;

    public Bounds Screen => new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
    public Pixel Position => GetPhysicalCursorPos(out var position) ? position : throw Refusal.Changed();
    public long Milliseconds => clock.ElapsedMilliseconds;
    public bool EscapeDown => GetAsyncKeyState(0x1B) < 0;

    public IDisposable TakeOver() => new MouseShield();

    public void WaitUntil(long deadline, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Ordinary waits end on the 15.6 ms system tick, which is too coarse for 8 ms pointer samples.
        for (var remaining = Remaining(); remaining > 0; remaining = Remaining())
        {
            var due = -remaining;
            if (!SetWaitableTimer(timer.SafeWaitHandle, in due, 0, 0, 0, false))
                throw new InvalidOperationException("The input timer could not be set.");
            if (WaitHandle.WaitAny([token.WaitHandle, timer]) == 0)
                token.ThrowIfCancellationRequested();
        }
        // In units of 100 ns, like the timer.
        long Remaining() => deadline * TimeSpan.TicksPerMillisecond - clock.Elapsed.Ticks;
    }

    private static EventWaitHandle PreciseTimer()
    {
        const uint highResolution = 2, access = 0x1F0003;
        var handle = CreateWaitableTimerExW(0, 0, highResolution, access);
        if (handle.IsInvalid)
            handle = CreateWaitableTimerExW(0, 0, 0, access);
        if (handle.IsInvalid)
            throw new InvalidOperationException("The input timer could not be created.");
        var timer = new EventWaitHandle(false, EventResetMode.AutoReset);
        timer.SafeWaitHandle.Dispose();
        timer.SafeWaitHandle = handle;
        return timer;
    }

    public void Send(Input input, Pixel? at = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (input.Type == 1)
            {
                var key = input.Events.Keyboard;
                Inject([input]);
                if ((key.Flags & Up) == 0)
                    heldKeys.Add(Released(input));
                else
                    heldKeys.RemoveAll(k => k.Events.Keyboard.Vk == key.Vk && k.Events.Keyboard.Scan == key.Scan);
                return;
            }
            var flags = input.Events.Mouse.Flags;
            if (flags is LeftUp or RightUp)
            {
                if (pendingRelease != flags)
                    throw new InvalidOperationException("No matching button is held.");
            }
            Inject(at is { } point ? [MoveTo(point, Screen), input] : [input]);
            // Keep the obligation if Windows refused the release; Dispose tries once more.
            if (flags is LeftUp or RightUp)
                pendingRelease = 0;
            if (flags is LeftDown or RightDown)
                pendingRelease = flags == LeftDown ? LeftUp : RightUp;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            // Main may time out while the worker is still validating a drag.
            Input[] releases = [.. heldKeys.AsEnumerable().Reverse(), .. pendingRelease == 0 ? [] : new[] { Pointer(pendingRelease) }];
            if (releases.Length > 0)
                Inject(releases);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint security, nint name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, in long due, int period, nint routine, nint argument, bool resume);

    [DllImport("user32.dll")]
    private static extern bool GetPhysicalCursorPos(out Pixel point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MapVirtualKeyW(uint code, uint kind);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int metric);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);
}
