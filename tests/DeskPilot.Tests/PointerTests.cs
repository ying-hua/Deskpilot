using System.IO;
using System.Text.Json;
using DeskPilot.Windowing;

namespace DeskPilot.Tests;

internal static partial class Checks
{
    private const int TrajectorySeed = 20261228;

    private static double Distance(Pixel a, Pixel b) => Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));

    // The part of a control an action may aim at.
    private static Bounds Inner(Bounds b) => new(b.X + (int)(b.Width * 0.15), b.Y + (int)(b.Height * 0.15),
        (int)(b.Width * 0.7) + 2, (int)(b.Height * 0.7) + 2);

    private static void Aiming()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        var window = d.Resolve(d.Window.Id);
        var rect = d.Button.View.Bounds!.Value;
        var tree = d.Inspect(window);
        var plan = new ActionPlan(new Command("click"), window, d.Button, rect.Center, null);
        Pixel[] Points(Tree among, Func<ActionPlan, bool> hits) =>
            Enumerable.Range(0, 400).Select(seed => plan.Aim(among, hits, new Random(seed)).From!.Value).ToArray();
        var points = Points(tree, _ => true);
        Require(points.All(Inner(rect).Contains) && points.Distinct().Count() > 250 && points.Count(p => p == rect.Center) < 10 &&
            points.Max(p => p.X) - points.Min(p => p.X) > rect.Width / 2 && points.Max(p => p.Y) - points.Min(p => p.Y) > rect.Height / 2 &&
            Math.Abs(points.Average(p => p.X) - rect.Center.X) < 3 && Math.Abs(points.Average(p => p.Y) - rect.Center.Y) < 2,
            "The aim is fixed, lopsided or too close to the edge.");
        Console.WriteLine($"  400 aims in {rect.Width}x{rect.Height}: {points.Distinct().Count()} points, " +
            $"x {points.Min(p => p.X) - rect.X}-{points.Max(p => p.X) - rect.X}, y {points.Min(p => p.Y) - rect.Y}-{points.Max(p => p.Y) - rect.Y}.");
        // Half of the button is covered, or holds a button of its own.
        var middle = rect.Center.X;
        Require(Points(tree, p => p.From!.Value.X < middle).All(p => p.X <= middle), "A covered point was chosen.");
        var close = d.Button with { View = d.Button.View with { Id = 9, Parent = 2, Bounds = rect with { X = middle, Width = rect.Width / 2 } } };
        Require(Points(new Tree([.. tree.Controls, close], false), _ => true).Count(p => p.X >= middle) < 20, "The aim landed on a nested button.");
        Require(Points(tree, _ => false).All(p => p == rect.Center), "Without a usable point the centre was not kept.");
        Require((plan with { Command = new Command("focus") }).Aim(tree, _ => true, new Random(1)).From == rect.Center, "A keyboard action was moved.");
    }

    private static double CheckCurve(Pixel start, Pixel end, TraceEvent[] moves, long started = 0)
    {
        var length = Distance(start, end);
        Require(moves.Length >= 12 && moves[^1].Position == end && moves[0].AtMs > started,
            "Motion jumped, skipped the endpoint or did not use timed samples.");
        var peak = 0.0;
        var previous = new TraceEvent(started, "start", start);
        foreach (var step in moves)
        {
            Require(step.AtMs - previous.AtMs >= 8 && step.Position != previous.Position,
                "The gesture burst queued positions or emitted duplicate samples.");
            var cross = (step.Position.Y - start.Y) * (end.X - start.X) - (step.Position.X - start.X) * (end.Y - start.Y);
            peak = Math.Max(peak, Math.Abs(cross) / length);
            previous = step;
        }
        Require(peak > length * 0.1, "The pointer path was too close to a straight line.");
        Require(moves.Zip(moves.Skip(1), (a, b) => Distance(a.Position, b.Position)).Max() < 0.15 * length &&
            Distance(moves[^2].Position, end) < 0.05 * length, "The cursor jumped or landed at full speed.");
        return peak;
    }

    private static double[] SpeedByFifth(Pixel start, TraceEvent[] moves)
    {
        var interval = moves[^1].AtMs / 5.0;
        var pixelsPerSecond = new double[5];
        var previous = new TraceEvent(0, "start", start);
        foreach (var step in moves)
        {
            var speed = Distance(step.Position, previous.Position) * 1000 / (step.AtMs - previous.AtMs);
            for (var i = 0; i < pixelsPerSecond.Length; i++)
            {
                var overlap = Math.Min(step.AtMs, interval * (i + 1)) - Math.Max(previous.AtMs, interval * i);
                if (overlap > 0)
                    pixelsPerSecond[i] += speed * overlap / interval;
            }
            previous = step;
        }
        return pixelsPerSecond;
    }

    // Root-mean-square distance in pixels from the best polynomials x(t) and y(t) of the given degree.
    private static double PolynomialResidual(IReadOnlyList<Waypoint> route, int degree)
    {
        var last = (double)route[^1].AtMs;
        var basis = new List<double[]>();
        for (var power = 0; power <= degree; power++)
        {
            // Orthogonalize twice: raw powers are nearly parallel at higher degrees.
            var row = power == 0 ? route.Select(_ => 1.0).ToArray()
                : basis[^1].Zip(route, (value, p) => value * (2 * p.AtMs / last - 1)).ToArray();
            for (var pass = 0; pass < 2; pass++)
                foreach (var other in basis)
                {
                    var dot = row.Zip(other, (a, b) => a * b).Sum();
                    row = row.Zip(other, (a, b) => a - dot * b).ToArray();
                }
            var norm = Math.Sqrt(row.Sum(v => v * v));
            basis.Add(row.Select(v => v / norm).ToArray());
        }
        double Squares(Func<Waypoint, double> axis)
        {
            var rest = route.Select(axis).ToArray();
            foreach (var row in basis)
            {
                var dot = rest.Zip(row, (a, b) => a * b).Sum();
                rest = rest.Zip(row, (a, b) => a - dot * b).ToArray();
            }
            return rest.Sum(v => v * v);
        }
        return Math.Sqrt((Squares(p => p.Position.X) + Squares(p => p.Position.Y)) / route.Count);
    }

    private static void Wobbles()
    {
        // A rounded, unperturbed Bezier curve for comparison.
        var smooth = Enumerable.Range(0, 91).Select(i =>
        {
            var u = i / 90.0;
            var t = u * u * (3 - 2 * u);
            return new Waypoint(i * 8, new Pixel((int)Math.Round(130 + 670 * t + 4 * t * (1 - t) * 47),
                (int)Math.Round(490 - 260 * t + 4 * t * (1 - t) * 121)));
        }).ToArray();
        var visible = new Bounds(64, 56, 960, 560);
        var residuals = new List<double>();
        var turns = new List<int>();
        var longest = 0.0;
        for (var seed = 0; seed < 128; seed++)
        {
            var route = PointerPath.Plan(new(130, 490), new(800, 230), visible.Contains, new Random(seed));
            residuals.Add(PolynomialResidual(route, 9));
            var steps = route.Zip(route.Skip(1), (a, b) => (X: b.Position.X - a.Position.X, Y: b.Position.Y - a.Position.Y)).ToArray();
            turns.Add(steps.Zip(steps.Skip(1), (a, b) => Math.Sign((long)a.X * b.Y - (long)a.Y * b.X)).Where(s => s != 0)
                .Aggregate((Last: 0, Count: 0), (s, sign) => (sign, s.Count + (s.Last != 0 && s.Last != sign ? 1 : 0))).Count);
            // The average step is about 8 px; the pace may at most briefly multiply it.
            longest = Math.Max(longest, steps.Max(s => Math.Sqrt(s.X * s.X + s.Y * s.Y)));
        }
        var plain = PolynomialResidual(smooth, 9);
        Console.WriteLine($"  Degree-9 fit residual: {residuals.Min():F2}–{residuals.Max():F2} px RMS, smooth curve {plain:F2} px; " +
            $"{turns.Min()}–{turns.Max()} changes of turning direction; longest step {longest:F0} px.");
        Require(longest < 45, "The cursor jumped.");
        Require(plain < 0.6 && residuals.Min() > 2 * plain && turns.Min() >= 8, "The path is still a smooth low-order curve.");
        Require(PointerPath.Plan(new(130, 490), new(800, 230), visible.Contains, new Random(1))
            .SequenceEqual(PointerPath.Plan(new(130, 490), new(800, 230), visible.Contains, new Random(1))) &&
            PolynomialResidual(PointerPath.Plan(new(0, 0), new(20, 0), new Bounds(0, 0, 40, 40).Contains, new Random(1)), 5) < 0.6,
            "The wobble is not reproducible from its seed, or disturbs a short move.");
    }

    private static void Variation()
    {
        var start = new Pixel(130, 490);
        var end = new Pixel(800, 230);
        var visible = new Bounds(64, 56, 960, 560);
        var durations = new HashSet<int>();
        var peaks = new List<double>();
        var fastest = new int[5];
        var swings = new List<double>();
        var peaksOfSpeed = new List<int>();
        for (var seed = 0; seed < 128; seed++)
        {
            var route = PointerPath.Plan(start, end, visible.Contains, new Random(seed));
            var moves = route.Skip(1).Select(p => new TraceEvent(p.AtMs, "move", p.Position)).ToArray();
            Require(route[0] == new Waypoint(0, start) && route.All(p => visible.Contains(p.Position)),
                "Variation changed the starting point or crossed a boundary.");
            peaks.Add(CheckCurve(start, end, moves));
            durations.Add(route[^1].AtMs);
            var speeds = SpeedByFifth(start, moves);
            fastest[Array.IndexOf(speeds, speeds.Max())]++;
            // Average speed over 64 ms windows, without the first and last tenth.
            var middle = Enumerable.Range(0, moves.Length - 8).Select(i =>
                    (At: moves[i].AtMs, Speed: Enumerable.Range(i, 8).Sum(j => Distance(moves[j].Position, moves[j + 1].Position)) /
                        (moves[i + 8].AtMs - moves[i].AtMs)))
                .Where(s => s.At > route[^1].AtMs * 0.1 && s.At < route[^1].AtMs * 0.8).Select(s => s.Speed).ToArray();
            swings.Add(middle.Max() / middle.Min());
            peaksOfSpeed.Add(Enumerable.Range(3, middle.Length - 6).Count(i =>
                middle[i] == middle[(i - 3)..(i + 4)].Max() && middle[i] > middle.Min() * 1.1));
        }
        Require(durations.Count > 25 && durations.Min() >= 602 && durations.Max() <= 852 &&
            peaks.Min() >= 108 && peaks.Max() <= 154 && peaks.Max() - peaks.Min() > 18, "Variation was constant, excessive or only changed total duration.");
        Console.WriteLine($"  Fastest fifth by seed: {string.Join("/", fastest)}; mid-course speed swing {swings.Min():F1}–{swings.Max():F1}x " +
            $"(median {swings.Order().ElementAt(64):F1}x); {peaksOfSpeed.Min()}–{peaksOfSpeed.Max()} speed peaks (mean {peaksOfSpeed.Average():F1}).");
        // A fixed rise and fall would always be fastest in the middle, with a single peak.
        Require(fastest.Max() < 64 && fastest[..4].Min() >= 8 && swings.Order().ElementAt(64) > 2 && peaksOfSpeed.Average() > 2,
            "The speed still follows one fixed profile.");
        Console.WriteLine($"  128 seeds: {durations.Min()}–{durations.Max()} ms, {peaks.Min():F1}–{peaks.Max():F1} px bend.");
    }

    private static void Trajectory(bool export)
    {
        using var f = new Fixture();
        var d = f.Desktop;
        var bounds = new Bounds(728, 204, 144, 52);
        var start = new Pixel(130, 490);
        d.Window = d.Window with { X = 64, Y = 56, Width = 960, Height = 560 };
        d.Button = d.Button with { View = d.Button.View with { Bounds = bounds } };
        d.Edit = d.Edit with { View = d.Edit.View with { Bounds = new Bounds(170, 90, 240, 48) } };
        d.Position = start;
        var token = f.Observe(f.Authorize());
        f.Click(token);
        var moves = d.Events.Where(e => e.Kind == "move").ToArray();
        var aim = d.Position;
        Require(Inner(bounds).Contains(aim), "The click was aimed outside the inner part of the button.");
        var peak = CheckCurve(start, aim, moves);
        var checks = d.Events.Where(e => e.Kind == "hit-test").ToArray();
        var click = d.Events.Single(e => e.Kind == "uia-invoke");
        Require(checks[0].Position == start && checks[^2].Position == aim &&
            checks[^2].AtMs >= moves[^1].AtMs && checks[^1].AtMs - checks[^2].AtMs >= 70 &&
            checks[^1].Position == aim && checks[^1].Target == aim && d.Events[^2] == checks[^1] &&
            d.Events[^1] == click && click.Position == aim && click.Target == aim &&
            d.Events.All(e => e.Kind is "move" or "hit-test" or "uia-invoke"), "Missing settled hit check or double click.");
        Reject("invalid_ticket", () => f.Click(token));
        var settle = click.AtMs - moves[^1].AtMs;
        var speed = SpeedByFifth(start, moves).Select(v => (int)Math.Round(v)).ToArray();
        Console.WriteLine($"  Synthetic: {moves.Length} moves, {moves[^1].AtMs} ms travel, {peak:F1} px bend, {settle} ms before Invoke.");
        Console.WriteLine($"  Speed (equal fifths, px/s): {string.Join(", ", speed)}");
        if (!export)
            return;

        var sample = new
        {
            source = "DeskPilot Controller + PointerGesture, synthetic button, simulated clock and recorded INPUT events",
            testSeed = TrajectorySeed,
            units = "physical screen pixels; ms since preflight",
            start,
            button = new { bounds, aim },
            travelMs = moves[^1].AtMs,
            peakOffsetPx = Math.Round(peak, 2),
            speedPxPerSecondByFifth = speed,
            settleMs = settle,
            points = moves.Prepend(new TraceEvent(0, "start", start)).Select(e => new { e.AtMs, e.Position.X, e.Position.Y }),
            events = d.Events.Where(e => e.Kind != "move")
        };
        Directory.CreateDirectory("artifacts");
        File.WriteAllText(Path.Combine("artifacts", "deskpilot-trajectory.json"),
            JsonSerializer.Serialize(sample, new JsonSerializerOptions(Program.Json) { WriteIndented = true }));
    }

    private static void Hover()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        const string slot = "hover-fixture";
        f.Run("windows", slot: slot);
        f.Run("authorize", new { window = d.Window.Id, access = "control", then = "none" }, slot);
        int Observe(bool screenshot = false) =>
            f.Run("observe", new { screenshot }, slot).GetProperty("revision").GetInt32();
        var first = Observe();
        var second = Observe();
        Reject("invalid_ticket", () => f.Run("move", new { revision = first, element = 2 }, slot));
        var start = d.Position;
        f.Run("move", new { revision = second, element = 2 }, slot);
        Require(Inner(d.Button.View.Bounds!.Value).Contains(d.Position), "The hover missed the button.");
        CheckCurve(start, d.Position, d.Events.Where(e => e.Kind == "move").ToArray());
        Reject("invalid_ticket", () => f.Run("move", new { revision = second, element = 2 }, slot));
        Reject("frame_required", () => f.Run("move-at", new { revision = Observe(), x = 10, y = 12 }, slot));
        Reject("bad_request", () => f.Run("move-at", new { revision = Observe(true), x = 516, y = 12 }, slot));
        f.Run("move-at", new { revision = Observe(true), x = 8, y = 8 }, slot);
        Require(d.Position == new Pixel(-1710, 80) && d.Sent.Count == 0 &&
            d.Events.All(e => e.Kind is "move" or "hit-test"), "Hover clicked or missed the PNG corner.");
        d.Events.Clear();
        f.Run("move-at", new { revision = Observe(true), x = 8, y = 8 }, slot);
        Require(!d.Events.Any(e => e.Kind == "move"), "A stationary hover moved the cursor.");
        var at = d.Milliseconds;
        f.Run("move-at", new { revision = Observe(true), x = 9, y = 8 }, slot);
        Require(d.Events.Single(e => e.Kind == "move").AtMs > at && d.Position == new Pixel(-1709, 80),
            "A one-pixel move jumped or overshot.");

        var edge = new Bounds(0, 0, 300, 120);
        var random = new Random(5);
        var inward = PointerPath.Plan(new(0, 119), new(299, 119), edge.Contains, random);
        Require(inward.All(p => edge.Contains(p.Position)) && inward.Min(p => p.Position.Y) < 90, "Did not bend inward at an edge.");
        var tiny = PointerPath.Plan(new(0, 0), new(3, 0), edge.Contains, random);
        Require(tiny.Any(p => p.Position.Y == 1) && tiny[^1].AtMs < inward[^1].AtMs, "Short motion lost its curve or timing.");
        Reject("unsafe_path", () => PointerPath.Plan(new(0, 0), new(20, 0), p => p.Y == 0, random));

        foreach (var mode in new[] { "toggle", "select" })
        {
            d.Button = d.Button with { View = d.Button.View with { Click = mode } };
            d.Events.Clear();
            f.Run("click", new { revision = Observe(), element = 2 }, slot);
            Require(d.Events.Where(e => e.Kind is not ("hit-test" or "move")).Single().Kind == "uia-" + mode,
                "A UIA control received extra input or the wrong pattern.");
        }
    }

    private static void PhysicalActions()
    {
        foreach (var name in new[] { "secondary", "click-at", "scroll", "drag" })
        {
            using var f = new Fixture();
            var d = f.Desktop;
            var start = d.Position;
            var target = new Pixel(-1550, 188);
            var observation = f.Observe(f.Authorize(), name != "secondary");
            object fields = name switch
            {
                "secondary" => new { observation, element = 2 },
                "click-at" => new { observation, x = 168, y = 116 },
                "scroll" => new { observation, x = 168, y = 116, ticks = -2 },
                _ => new { observation, x = 168, y = 116, toX = 440, toY = 276 }
            };
            f.Run(name, fields);
            var physical = d.Events.Where(e => e.Kind != "hit-test").ToArray();
            var approach = physical.TakeWhile(e => e.Kind == "move").ToArray();
            if (name == "secondary")
            {
                target = approach[^1].Position;
                Require(Inner(d.Button.View.Bounds!.Value).Contains(target), "The right click missed the button.");
            }
            CheckCurve(start, target, approach);
            var effect = physical[approach.Length..];
            Require(effect[0].Position == target && effect[0].AtMs - approach[^1].AtMs >= 70 && d.Sent.Count == 0,
                "The physical action did not wait for contact or also invoked UIA.");
            switch (name)
            {
                case "secondary":
                    Require(effect is [{ Kind: "right-down" }, { Kind: "right-up" }] &&
                        effect[1].AtMs - effect[0].AtMs is >= 66 and <= 134, "Wrong secondary click.");
                    break;
                case "click-at":
                    Require(effect is [{ Kind: "left-down" }, { Kind: "left-up" }], "Wrong left click.");
                    break;
                case "scroll":
                    Require(effect is [{ Kind: "wheel", Wheel: -240 }], "Wrong wheel direction or count.");
                    break;
                case "drag":
                    Require(effect[0].Kind == "left-down" && effect[^1].Kind == "left-up" &&
                        effect[1..^1].All(e => e.Kind == "move") && effect[^1].Position == new Pixel(-1278, 348),
                        "Drag did not hold the button only between its endpoints.");
                    CheckCurve(target, effect[^1].Position, effect[1..^1], effect[0].AtMs);
                    break;
            }
        }
        using var keyboard = new Fixture();
        var grant = keyboard.Authorize();
        keyboard.Run("focus", new { observation = keyboard.Observe(grant), element = 2 });
        keyboard.Run("set-value", new { observation = keyboard.Observe(grant), element = 3, text = "样例" });
        keyboard.Run("key", new { observation = keyboard.Observe(grant), element = 3, key = "Right" });
        keyboard.Run("type", new { observation = keyboard.Observe(grant), element = 3, text = "样例" });
        Require(keyboard.Desktop.Events.All(e => e.Kind == "hit-test"), "Keyboard or value actions moved the pointer.");
    }

    private static void Interruptions()
    {
        static void Block(Action<Fixture> setup, string code, bool moving = true)
        {
            using var f = new Fixture();
            var d = f.Desktop;
            var observation = f.Observe(f.Authorize());
            setup(f);
            Reject(code, () => f.Click(observation));
            Reject("invalid_ticket", () => f.Click(observation));
            Require(d.Sent.Count == 0 && d.Events.All(e => e.Kind is "hit-test" or "move") &&
                d.Events.Any(e => e.Kind == "move") == moving, "An unsafe gesture clicked, jumped or was retried.");
        }

        using (var outside = new Fixture())
        {
            // Another window covers the cursor outside the target. Pass over it, then click once inside.
            var o = outside.Desktop;
            o.Position = new Pixel(-1740, 90);
            o.Clear = p => p.X >= -1710;
            var before = outside.Authorize();
            outside.Click(outside.Observe(before));
            Require(o.Sent.Count == 1 && Inner(o.Button.View.Bounds!.Value).Contains(o.Position) &&
                o.Events.All(e => e.Kind is "move" or "hit-test" or "uia-invoke"), "The cursor could not enter, or pressed on the way.");
            o.Position = new Pixel(-1740, 90);
            o.Clear = p => p.X >= -1710 && p.X < -1600;
            Reject("obscured", () => outside.Click(outside.Observe(before)));
            o.Clear = p => p.X >= -1710 && p.X != -1440;
            Reject("unsafe_path", () => outside.Run("drag", new
            {
                observation = outside.Observe(before, true), x = 168, y = 116, toX = 440, toY = 276
            }));
            Require(o.Sent.Count == 1 && !o.Events.Any(e => e.Kind == "left-down"), "A covered target or drag was pressed.");
        }
        Block(f => f.Desktop.Clear = p => p.X != -1411, "unsafe_path", false);
        Block(f => f.Desktop.AfterEvent = e =>
        {
            if (e.Kind == "move")
                f.Desktop.Clear = p => p.X != -1411;
        }, "unsafe_path");
        Block(f => f.Desktop.AfterEvent = e =>
        {
            if (e.Kind == "move")
                f.Desktop.Position = e.Position with { X = e.Position.X - 3 };
        }, "busy");
        Block(f => f.Desktop.AfterEvent = e =>
        {
            if (e.Kind == "move")
                f.Desktop.Input = f.Desktop.Input with { Focus = 101 };
        }, "changed");
        Block(f => f.Desktop.AfterEvent = e =>
        {
            if (e.Kind == "move")
                f.Time.Advance(46);
        }, "invalid_ticket");
        Block(f => f.Desktop.AfterEvent = e =>
        {
            if (e.Kind == "hit-test" && e.Target == e.Position)
                f.Desktop.Button = f.Desktop.Button with { Runtime = "replaced-during-hover" };
        }, "changed");
        Block(f => f.Desktop.AfterEvent = e =>
        {
            if (e.Kind == "move" && f.Desktop.Button.View.Bounds!.Value.Contains(e.Position))
                f.Desktop.Hit = false;
        }, "obscured");

        using var coordinates = new Fixture();
        var d = coordinates.Desktop;
        var grant = coordinates.Authorize();
        var once = coordinates.Observe(grant, true);
        d.AfterEvent = e =>
        {
            if (e.Kind == "move")
                d.Frame = d.Frame with { Png = [7, 8, 9] };
        };
        Reject("changed", () => coordinates.Run("click-at", new { observation = once, x = 400, y = 50 }));
        Require(!d.Events.Any(e => e.Kind == "left-down"), "A changed hover frame was clicked.");
        d.AfterEvent = null;
        d.Events.Clear();
        d.DelayOnce = 95;
        coordinates.Run("move", new { observation = coordinates.Observe(grant), element = 3 });
        var moves = d.Events.Where(e => e.Kind == "move").ToArray();
        Require(moves.Length > 5 && moves.Zip(moves.Skip(1), (a, b) => b.AtMs - a.AtMs).All(ms => ms >= 8),
            "Delayed frames were sent in one burst.");
    }

    private static void TargetOnly()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        LocalStart(f);
        int Revision(bool screenshot = false) => f.Run("observe", new { screenshot }, LocalSlot).GetProperty("revision").GetInt32();
        int Presses() => d.Events.Count(e => e.Kind == "left-down");
        void ClickAt(int revision, int x, int y) => f.Run("click-at", new { revision, x, y }, LocalSlot);
        d.Paint(0, 0);

        // Progress on a page: another control's text, the title and pixels elsewhere all change, before and during the action.
        var step = 0;
        void Progress()
        {
            step++;
            d.Edit = d.Edit with { ContentHash = $"{step}%", View = d.Edit.View with { Name = $"{step}%" } };
            d.Window = d.Window with { Title = $"{step}% 上传" };
            d.Paint(300, 300);
        }
        d.AfterEvent = _ => Progress();
        d.DuringCapture = Progress;
        var revision = Revision(true);
        Progress();
        ClickAt(revision, 168, 116);
        revision = Revision(true);
        Progress();
        ClickAt(revision, 400, 50);
        revision = Revision(true);
        Progress();
        f.Run("drag", new { revision, x = 168, y = 116, toX = 440, toY = 200 }, LocalSlot);
        revision = Revision();
        Progress();
        f.Run("secondary", new { revision, element = 2 }, LocalSlot);
        Require(Presses() == 3 && d.Events.Count(e => e.Kind == "right-down") == 1 && step > 100, "A change elsewhere stopped an action.");

        // A row appears above the target and shifts the numbers. The observed control is still the one that is used.
        revision = Revision();
        d.Edit = d.Edit with { View = d.Edit.View with { Id = 2 } };
        d.Button = d.Button with { View = d.Button.View with { Id = 3 } };
        d.Sent.Clear();
        f.Run("click", new { revision, element = 2 }, LocalSlot);
        Require(d.Sent.Single().Element?.Runtime == "button", "The action went to whatever now has the number.");
        d.Edit = d.Edit with { View = d.Edit.View with { Id = 3 } };
        d.Button = d.Button with { View = d.Button.View with { Id = 2 } };
        d.AfterEvent = null;
        d.DuringCapture = null;

        // The target itself changes: its picture before setting off, its text, place or identity.
        var pressed = Presses();
        var named = d.Button;
        foreach (var (x, y, name) in new[] { (168, 116, ""), (400, 50, "确定") })
        {
            d.Button = named with { View = named.View with { Name = name } };
            revision = Revision(true);
            d.Paint(x, y);
            Reject("changed", () => ClickAt(revision, x, y));
        }
        d.Button = named;
        // The cursor was over the button in the picture and has left it since: same name, other colour, slightly smaller.
        revision = Revision(true);
        d.Paint(168, 116);
        d.Button = named with { View = named.View with { Bounds = new Bounds(-1588, 171, 76, 34) } };
        ClickAt(revision, 168, 116);
        Require(Presses() == ++pressed, "A hover effect before setting off stopped the click.");
        d.Button = named;
        revision = Revision(true);
        d.Paint(440, 200);
        Reject("changed", () => f.Run("drag", new { revision, x = 168, y = 116, toX = 440, toY = 200 }, LocalSlot));
        var button = d.Button;
        foreach (var other in new[]
        {
            button with { Runtime = "replaced" }, button with { ContentHash = "other" },
            button with { View = button.View with { Name = "删除" } },
            button with { View = button.View with { Bounds = button.View.Bounds!.Value with { Y = 200 } } }
        })
        {
            revision = Revision();
            d.Button = other;
            Reject("changed", () => f.Run("secondary", new { revision, element = 2 }, LocalSlot));
            d.Button = button;
        }

        // A button that lights up and grows under the cursor is pressed. One that becomes something else is not.
        void OnHover(Action change)
        {
            d.Position = new Pixel(-1300, 430);
            var done = false;
            d.AfterEvent = e =>
            {
                if (done || e.Kind != "move" || !button.View.Bounds!.Value.Contains(e.Position))
                    return;
                done = true;
                change();
            };
        }
        revision = Revision(true);
        OnHover(() =>
        {
            d.Paint(168, 116);
            d.Button = button with { View = button.View with { Bounds = new Bounds(-1592, 168, 84, 40) } };
        });
        ClickAt(revision, 168, 116);
        Require(Presses() == pressed + 1, "A hover effect stopped the click.");
        d.Button = button;
        foreach (var other in new[] { button with { Runtime = "overlay" }, button with { View = button.View with { Name = "删除" } } })
        {
            revision = Revision(true);
            OnHover(() =>
            {
                d.Paint(168, 116);
                d.Button = other;
            });
            Reject("changed", () => ClickAt(revision, 168, 116));
            d.Button = button;
        }
        Require(Presses() == pressed + 1, "A changed target was pressed.");
        d.AfterEvent = null;

        // Something protected anywhere in the window still stops everything.
        revision = Revision();
        d.BeforeInspect = () => throw Refusal.Protected(Protection.SensitiveControl);
        Reject("protected", () => f.Run("secondary", new { revision, element = 2 }, LocalSlot));

        var small = new Frame([1], 40, 40, 0, 0) { Tiles = FrameTiles.Of(new byte[40 * 40 * 4], 40, 40) };
        var pixels = new byte[40 * 40 * 4];
        pixels[(39 * 40 + 39) * 4] = 1;
        var changed = FrameStamp.Of(small with { Tiles = FrameTiles.Of(pixels, 40, 40) });
        Require(FrameStamp.Of(small).Matches(changed, new(10, 10)) && !FrameStamp.Of(small).Matches(changed, new(36, 36)) &&
            !FrameStamp.Of(small).Matches(changed, new(24, 24)) && FrameStamp.Of(small).Matches(changed, new(23, 39)),
            "A changed pixel was missed near the point, or noticed far from it.");
    }

    private static void Takeover()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        LocalStart(f);
        int Revision() => f.Run("observe", new { screenshot = true }, LocalSlot).GetProperty("revision").GetInt32();
        var hand = new Random(3);
        // The user moves the mouse all the time, sometimes far away.
        d.BeforeState = () => d.Position = new Pixel(d.Position.X + hand.Next(-30, 31), d.Position.Y + hand.Next(-30, 31));
        d.BeforeInspect = () => d.Position = new Pixel(-1300 + hand.Next(100), 430);
        foreach (var name in new[] { "click-at", "secondary", "scroll", "drag" })
        {
            d.Events.Clear();
            var revision = Revision();
            f.Run(name, name switch
            {
                "click-at" => new { revision, x = 168, y = 116 },
                "secondary" => new { revision, element = 2 },
                "scroll" => new { revision, x = 168, y = 116, ticks = 1 },
                _ => new { revision, x = 168, y = 116, toX = 440, toY = 276 }
            }, LocalSlot);
            var effect = d.Events.Where(e => e.Kind is not ("move" or "hit-test")).ToArray();
            var target = new Pixel(-1550, 188);
            Require(effect.Length == (name == "scroll" ? 1 : 2) && (name == "secondary"
                    ? d.Button.View.Bounds!.Value.Contains(effect[0].Position) && effect[0].Position == effect[1].Position
                    : effect[0].Position == target && effect[^1].Position == (name == "drag" ? new Pixel(-1278, 348) : target)),
                $"{name} missed its point while the user moved the mouse.");
            Require(d.Shields == 0, "The user's mouse stayed blocked.");
        }
        // Only a held button or key makes the action wait, and Esc still stops it.
        var last = Revision();
        d.BeforeState = f.Indicator.Escape;
        ExpectFailure("interrupted", "control_stopped", () => f.Run("click-at", new { revision = last, x = 168, y = 116 }, LocalSlot));
    }

    private static void DragRelease()
    {
        using (var preflight = new Fixture())
        {
            var d = preflight.Desktop;
            var grant = preflight.Authorize();
            d.Position = new Pixel(-1680, 90);
            d.Clear = p => p.X != -1440;
            Reject("unsafe_path", () => preflight.Run("drag", new
            {
                observation = preflight.Observe(grant, true), x = 168, y = 116, toX = 440, toY = 276
            }));
            d.Window = d.Window with { Width = 2500 };
            d.Frame = d.Frame with { Width = 2516 };
            Reject("bad_request", () => preflight.Run("drag", new
            {
                observation = preflight.Observe(grant, true), x = 168, y = 116, toX = 2217, toY = 276
            }));
            Require(d.Events.All(e => e.Kind == "hit-test"), "An invalid drag started the approach or pressed a button.");
        }
        foreach (var reason in new[] { "focus", "button", "cancel", "obstacle" })
        {
            using var cancel = new CancellationTokenSource();
            using var f = new Fixture();
            var d = f.Desktop;
            var once = f.Observe(f.Authorize(), true);
            var heldMoves = 0;
            d.AfterEvent = e =>
            {
                if (!d.LeftHeld || e.Kind != "move" || ++heldMoves != 4)
                    return;
                switch (reason)
                {
                    case "focus": d.Input = d.Input with { Foreground = 900 }; break;
                    case "button": d.Input = d.Input with { Busy = true }; break;
                    case "cancel": cancel.Cancel(); break;
                    case "obstacle": d.Clear = p => p.X != -1440; break;
                }
            };
            void Drag() => f.Run("drag", new { observation = once, x = 168, y = 116, toX = 440, toY = 276 }, token: cancel.Token);
            try
            {
                if (reason == "cancel")
                {
                    Drag();
                    throw new InvalidOperationException("Cancellation was ignored.");
                }
                Reject(reason switch { "focus" => "changed", "button" => "busy", _ => "unsafe_path" }, Drag);
            }
            catch (OperationCanceledException) when (reason == "cancel" && cancel.IsCancellationRequested) { }
            Require(!d.LeftHeld && d.Events.Count(e => e.Kind == "left-down") == 1 &&
                d.Events.Count(e => e.Kind == "left-up") == 1 && d.Events[^1].Kind == "left-up" &&
                d.Events[^1].Position != new Pixel(-1278, 348) && d.Shields == 0, "An interrupted drag jumped to the end or left a button held.");
        }
    }
}
