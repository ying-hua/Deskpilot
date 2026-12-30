using System.IO;
using System.Text.Json;

namespace DeskPilot.Tests;

internal static partial class Checks
{
    private sealed record Leg(int EndIndex, long EndAtMs, double DisplacementPx, double ArcPx, double SpeedPxPerSecond,
        double HeadingDegrees, double? TurnDegrees, double BendPx);

    private static Leg[] RecordedLegs(FakeDesktop d, Pixel start, int segments)
    {
        Require(d.Sent.Count == 0 && d.Events.All(e => e.Kind is "move" or "hit-test") && !d.LeftHeld && !d.RightHeld,
            "Random motion emitted a non-movement action.");
        var points = d.Events.Where(e => e.Kind == "move").Prepend(new TraceEvent(0, "start", start)).ToArray();
        var hits = d.Events.Where(e => e.Kind == "hit-test").ToArray();
        Require(hits.Length == 2 * segments && d.Events.Take(segments).All(e => e.Kind == "hit-test") &&
            d.Events[^1] == hits[^1] && d.Milliseconds <= 15000, "Missing preflight or endpoint check, or unbounded motion.");
        var window = new Bounds(d.Window.X, d.Window.Y, d.Window.Width, d.Window.Height);
        var diagonal = Distance(new(0, 0), new(window.Width, window.Height));
        Require(points.All(p => window.Contains(p.Position)) &&
            points.Zip(points.Skip(1), (a, b) => b.AtMs - a.AtMs >= 8 && a.Position != b.Position).All(ok => ok),
            "Pointer escaped the window, jumped or duplicated a point.");

        var legs = new List<Leg>();
        var first = 0;
        for (var i = 0; i < segments; i++)
        {
            var hit = hits[segments + i];
            var last = Array.FindLastIndex(points, e => e.AtMs <= hit.AtMs);
            var from = points[first].Position;
            var to = points[last].Position;
            Require(last >= first + 12 && hits[i].Target == to && hit.Target == to && hit.Position == to,
                "A leg skipped its checked endpoint or jumped.");
            var moves = points[(first + 1)..(last + 1)].Select(e => e with { AtMs = e.AtMs - points[first].AtMs }).ToArray();
            var speeds = SpeedByFifth(from, moves);
            Require(speeds.Min() > 0 && speeds.Max() > 1.1 * speeds.Min(), "A random leg stopped or ran at constant speed.");
            var dx = to.X - from.X;
            var dy = to.Y - from.Y;
            var displacement = Distance(from, to);
            var length = points[first..last].Zip(moves, (a, b) => Distance(a.Position, b.Position)).Sum();
            var speed = 1000 * length / moves[^1].AtMs;
            var bend = moves.Max(p => Math.Abs(dx * (p.Position.Y - from.Y) - dy * (p.Position.X - from.X))) / displacement;
            Require(displacement >= 0.35 * diagonal && bend > 0.05 * displacement, "Insufficient range or lost curvature.");
            var heading = double.RadiansToDegrees(Math.Atan2(dy, dx));
            double? turn = null;
            if (i != 0)
            {
                turn = Math.Abs(Math.IEEERemainder(heading - legs[^1].HeadingDegrees, 360));
                var previous = legs[^1].SpeedPxPerSecond;
                Require(turn is >= 60 and <= 165 && Math.Abs(turn.Value - (legs[^1].TurnDegrees ?? 0)) >= 12 &&
                    Math.Max(previous, speed) > 1.2 * Math.Min(previous, speed),
                    "Consecutive directions or speeds did not vary enough.");
            }
            legs.Add(new Leg(last, points[last].AtMs, displacement, length, speed, heading, turn, bend));
            first = last;
        }
        Require(first == points.Length - 1 && (segments < 3 ||
            legs.Max(l => l.SpeedPxPerSecond) / legs.Min(l => l.SpeedPxPerSecond) > 1.9), "Missing motion or speed range.");
        return legs.ToArray();
    }

    private static void RandomTrajectory(bool export)
    {
        using var f = new Fixture();
        var d = f.Desktop;
        d.Window = d.Window with { X = 80, Y = 70, Width = 1280, Height = 720 };
        d.Button = d.Button with { View = d.Button.View with { Bounds = new Bounds(780, 240, 120, 44) } };
        d.Edit = d.Edit with { View = d.Edit.View with { Bounds = new Bounds(120, 120, 260, 36) } };
        var start = d.Position = new Pixel(720, 430);
        var observation = f.Observe(f.Authorize());
        var result = f.Run("move-random", new { observation });
        Require(Text(result, "dispatched") == "move-random" && result.GetProperty("segments").GetInt32() == 5 &&
            result.GetProperty("observeAgain").GetBoolean(), "Unexpected default dispatch response.");
        Reject("invalid_ticket", () => f.Run("move-random", new { observation }));
        var legs = RecordedLegs(d, start, 5);
        var points = d.Events.Where(e => e.Kind == "move").Prepend(new TraceEvent(0, "start", start)).ToArray();
        Console.WriteLine($"  Random: {points.Length - 1} moves / {legs[^1].EndAtMs} ms. " +
            $"Arc lengths: {string.Join(", ", legs.Select(l => Math.Round(l.ArcPx)))} px. " +
            $"Speeds: {string.Join(", ", legs.Select(l => Math.Round(l.SpeedPxPerSecond)))} px/s.");
        if (!export)
            return;

        var sample = new
        {
            source = "DeskPilot Controller + PointerGesture, synthetic window, simulated clock and recorded INPUT events",
            testSeed = TrajectorySeed,
            units = "physical screen pixels, ms from preflight, zero-based point indices; hit-test is read-only",
            command = "move-random",
            window = new { d.Window.X, d.Window.Y, d.Window.Width, d.Window.Height },
            start,
            segmentEndIndices = legs.Select(l => l.EndIndex),
            segments = legs,
            points = points.Select(e => new { e.AtMs, e.Position.X, e.Position.Y }),
            events = d.Events.Where(e => e.Kind != "move").Select(e => new { e.AtMs, e.Kind, e.Position, e.Target })
        };
        Directory.CreateDirectory("artifacts");
        File.WriteAllText(Path.Combine("artifacts", "deskpilot-random-trajectory.json"),
            JsonSerializer.Serialize(sample, new JsonSerializerOptions(Program.Json) { WriteIndented = true }));
    }

    private static void RandomRequests()
    {
        const string slot = "random-test";
        using var f = new Fixture();
        foreach (var bad in new object?[] { 0, 1, 9, -1, 3.5, "5", false, null })
            Reject("bad_request", () => f.Run("move-random", new { revision = 1, segments = bad }, slot));
        foreach (var field in new[] { "seed", "path", "x", "y", "element", "speed", "duration", "observation", "loop" })
            Reject("bad_request", () => f.Run("move-random", new Dictionary<string, int> { ["revision"] = 1, [field] = 1 }, slot));
        Reject("bad_request", () => f.Run("move-random", new { segments = 5 }, slot));
        Reject("bad_request", () => f.Run("move-random", new { revision = 1 }));
        f.Run("windows", slot: slot);
        f.Run("authorize", new { window = f.Desktop.Window.Id, access = "read", then = "none" }, slot);
        f.Run("observe", slot: slot);
        Reject("invalid_ticket", () => f.Run("move-random", new { revision = 1 }, slot));
        Require(f.Desktop.Events.Count == 0, "A read-only grant moved the pointer.");

        foreach (var segments in new[] { 2, 8 })
        {
            using var local = new Fixture();
            var d = local.Desktop;
            var start = d.Position;
            local.Run("windows", slot: slot);
            local.Run("authorize", new { window = d.Window.Id, access = "control", then = "none" }, slot);
            var stale = local.Run("observe", slot: slot).GetProperty("revision").GetInt32();
            var revision = local.Run("observe", new { screenshot = true }, slot).GetProperty("revision").GetInt32();
            Reject("invalid_ticket", () => local.Run("move-random", new { revision = stale }, slot));
            var result = local.Run("move-random", new { revision, segments }, slot);
            Require(result.GetProperty("segments").GetInt32() == segments, "Did not honor the segment count.");
            Reject("invalid_ticket", () => local.Run("move-random", new { revision, segments }, slot));
            RecordedLegs(d, start, segments);
        }
    }

    private static void RandomCoverage()
    {
        var directions = new HashSet<int>();
        var rates = new HashSet<int>();
        var refused = new List<int>();
        Bounds[] windows = [new(0, 0, 1280, 720), new(-900, -800, 640, 960), new(-100, 20, 320, 200)];
        for (var seed = 0; seed < 128; seed++)
        {
            var window = windows[seed % windows.Length];
            var start = seed % 2 == 0 ? window.Center : new Pixel(window.X, window.Y);
            var count = 2 + seed % 7;
            var diagonal = Distance(new(0, 0), new(window.Width, window.Height));
            IReadOnlyList<IReadOnlyList<Waypoint>> legs;
            try
            {
                legs = RandomMotion.Plan(window, window, start, count, window.Contains, new Random(seed));
            }
            catch (Refusal error) when (error.Code == "unsafe_path")
            {
                refused.Add(seed);
                continue;
            }
            var ends = legs.Select(l => l[^1].Position).Prepend(start).ToArray();
            Require(legs.Count == count && ends.Max(p => p.X) - ends.Min(p => p.X) >= 0.4 * window.Width &&
                ends.Max(p => p.Y) - ends.Min(p => p.Y) >= 0.35 * window.Height, $"Insufficient window coverage, seed {seed}.");
            for (var i = 0; i < count; i++)
            {
                var end = ends[i + 1];
                Require(legs[i][0].Position == ends[i] && Distance(ends[i], end) >= 0.35 * diagonal &&
                    legs[i].All(p => window.Contains(p.Position)) &&
                    Math.Min(end.X - window.X, window.X + window.Width - 1 - end.X) >= window.Width * 0.06 &&
                    Math.Min(end.Y - window.Y, window.Y + window.Height - 1 - end.Y) >= window.Height * 0.06,
                    $"Unsafe or short leg, seed {seed}.");
            }
            directions.Add((int)Math.Round(Math.Atan2(ends[1].Y - start.Y, ends[1].X - start.X) * 10));
            rates.Add((int)(1000 * Distance(start, ends[1]) / (diagonal * legs[0][^1].AtMs) * 100));
        }
        Require(refused.Count == 0, $"Rejected unobstructed windows for seeds: {string.Join(", ", refused)}");
        Require(directions.Count > 16 && rates.Count > 20, "Different random seeds repeated the same direction or pace.");
    }

    private static void RandomStops()
    {
        static void Stop(string error, Action<Fixture> setup, bool moved = false)
        {
            using var f = new Fixture();
            setup(f);
            var observation = f.Observe(f.Authorize());
            Reject(error, () => f.Run("move-random", new { observation }));
            Reject("invalid_ticket", () => f.Run("move-random", new { observation }));
            Require(f.Desktop.Events.Any(e => e.Kind == "move") == moved && f.Desktop.Sent.Count == 0 &&
                f.Desktop.Events.All(e => e.Kind is "move" or "hit-test"), "Unexpected dispatch or no interruption.");
        }

        Stop("not_foreground", f => f.Desktop.Input = f.Desktop.Input with { Foreground = 302 });
        Stop("unsafe_path", f => f.Desktop.Position = new Pixel(-1900, 100));
        Stop("unsafe_path", f =>
        {
            f.Desktop.Window = f.Desktop.Window with { Width = 220, Height = 180 };
            f.Desktop.Position = new Pixel(-1650, 180);
        });
        Stop("unsafe_path", f => f.Desktop.Clear = p => Distance(p, f.Desktop.Position) < 80);
        Stop("obscured", f => f.Desktop.AfterEvent = e =>
        {
            if (e.Kind == "hit-test" && f.Desktop.Events.Count == 4)
                f.Desktop.Hit = false;
        });
        foreach (var reason in new[] { "focus", "timeout", "expiry", "obstacle" })
        {
            var error = reason switch
            {
                "focus" => "changed", "expiry" => "invalid_ticket", "obstacle" => "unsafe_path", _ => "time_limit"
            };
            Stop(error, f => f.Desktop.AfterEvent = e =>
            {
                var d = f.Desktop;
                if (e.Kind != "move")
                    return;
                if (d.Events.Count(x => x.Kind == "move") > 1)
                    throw new InvalidOperationException($"Moved again after {reason}.");
                switch (reason)
                {
                    case "focus": d.Input = d.Input with { Focus = 505 }; break;
                    case "timeout": d.DelayOnce = 15000; break;
                    case "expiry": f.Time.Advance(46); break;
                    case "obstacle": d.Clear = _ => false; break;
                }
            }, moved: true);
        }
        Stop("protected", f => f.Desktop.AfterEvent = e =>
        {
            if (e.Kind == "hit-test" && e.AtMs > 0)
                f.Desktop.BeforeInspect = () => throw Refusal.Protected(Protection.SensitiveControl);
        }, moved: true);
    }
}
