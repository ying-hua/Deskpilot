namespace DeskPilot;

internal readonly record struct Waypoint(int AtMs, Pixel Position);

internal static class PointerPath
{
    internal const int SampleMs = 8;

    internal static Refusal Unsafe() => new("unsafe_path",
        "The cursor, destination or curved route is outside the visible authorized window or obstructed. Control is still active. Observe again before another attempt.");

    internal static IReadOnlyList<Waypoint> Plan(Pixel start, Pixel end, Func<Pixel, bool> allowed, Random random) =>
        TryPlan(start, end, allowed, random, null) ?? throw Unsafe();

    internal static IReadOnlyList<Waypoint>? TryPlan(Pixel start, Pixel end, Func<Pixel, bool> allowed,
        Random random, int? travelMs)
    {
        if (!allowed(start) || !allowed(end))
            return null;
        if (start == end)
            return [new(0, start)];

        var dx = (double)end.X - start.X;
        var dy = (double)end.Y - start.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 2)
            return [new(0, start), new(random.Next(56, 65), end)];

        var duration = travelMs ?? (int)Math.Round(Math.Clamp(120 + 22 * Math.Sqrt(length), 160, 1040)
            * (0.85 + 0.35 * random.NextDouble()));
        var height = 0.90 + 0.20 * random.NextDouble();
        var count = Math.Max(1, duration / SampleMs);
        var bend = Math.Max(1, Math.Min(length * 0.18, 200) * height);
        var side = travelMs.HasValue && random.Next(2) == 0 ? -1 : 1;
        var progress = Pace(count, random);
        var sway = Wobble(count, length, bend, random);
        var drift = Wobble(count, length, bend, random);
        foreach (var scale in new[] { 1.0, -1.0, 0.7, -0.7, 0.45, -0.45 })
        {
            var points = new List<Waypoint>(count + 1) { new(0, start) };
            var peak = 0.0;
            for (var i = 1; i < count; i++)
            {
                // Random pace along a quadratic Bezier; the signed bend is its midpoint offset.
                var t = progress[i];
                // The wobble fades out with the bend, so both ends stay exact and the landing is steady.
                var middle = 4 * t * (1 - t);
                var offset = middle * (bend * scale * side + sway[i]) / length;
                var along = t + middle * 0.4 * drift[i] / length;
                var p = new Pixel(checked((int)Math.Round(start.X + along * dx - dy * offset)),
                    checked((int)Math.Round(start.Y + along * dy + dx * offset)));
                if (p == end)
                    break;
                if (p == start || p == points[^1].Position)
                    continue;
                points.Add(new(i * duration / count, p));
                peak = Math.Max(peak, Math.Abs((p.Y - start.Y) * dx - (p.X - start.X) * dy) / length);
            }
            points.Add(new(duration, end));
            if (peak >= Math.Max(0.5, 0.4 * bend) && Clear(points, allowed))
                return points;
        }
        return null;
    }

    // Fraction of the way covered at each sample. The speed drifts at random and sometimes hesitates, with no fixed
    // rise and fall. Only a brief start and a gentler landing are kept. Progress never goes backwards.
    private static double[] Pace(int count, Random random)
    {
        const double keep = 0.876;
        var start = count * (0.03 + 0.07 * random.NextDouble());
        var landing = count * (0.06 + 0.12 * random.NextDouble());
        var pauses = Enumerable.Range(0, random.Next(3)).Select(_ => (At: count * (0.15 + 0.7 * random.NextDouble()),
            Width: 2.25 + 3.75 * random.NextDouble(), Depth: 0.4 + 0.45 * random.NextDouble())).ToArray();
        var progress = new double[count + 1];
        var drift = Normal(random);
        for (var i = 1; i <= count; i++)
        {
            drift = keep * drift + Math.Sqrt(1 - keep * keep) * Normal(random);
            var speed = Math.Clamp(Math.Exp(0.5 * drift + 0.12 * Normal(random)), 0.3, 2.6);
            foreach (var pause in pauses)
                speed *= 1 - pause.Depth * Math.Exp(-Math.Pow((i - pause.At) / pause.Width, 2));
            speed *= Math.Min(1, 0.4 + 0.6 * i / start) * Math.Min(1, 0.25 + 0.75 * (count - i) / landing);
            progress[i] = progress[i - 1] + speed;
        }
        var total = progress[count];
        return Array.ConvertAll(progress, p => p / total);
    }

    internal static double Normal(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    // Hand-like unsteadiness in pixels: a slow random drift plus a fine tremor. It is part of the plan, so every
    // resulting point still passes the same preflight. Short moves have no room for it.
    private static double[] Wobble(int count, double length, double bend, Random random)
    {
        var result = new double[count];
        if (length < 24)
            return result;
        var size = Math.Clamp(length * 0.006, 0.8, 4);
        var limit = Math.Min(2.5 * size, 0.35 * bend);
        const double keep = 0.862;
        var slow = Normal(random);
        for (var i = 0; i < count; i++)
        {
            slow = keep * slow + Math.Sqrt(1 - keep * keep) * Normal(random);
            result[i] = Math.Clamp(size * slow + 0.35 * size * Normal(random), -limit, limit);
        }
        return result;
    }

    internal static bool Clear(IReadOnlyList<Waypoint> points, Func<Pixel, bool> allowed)
    {
        for (var i = 1; i < points.Count; i++)
            if (!Clear(points[i - 1].Position, points[i].Position, allowed))
                return false;
        return true;
    }

    // Check intermediate pixels too, so a thin overlay cannot hide between two timed samples.
    internal static bool Clear(Pixel from, Pixel to, Func<Pixel, bool> allowed)
    {
        var dx = (long)to.X - from.X;
        var dy = (long)to.Y - from.Y;
        var steps = Math.Max(Math.Abs(dx), Math.Abs(dy));
        if (!allowed(from))
            return false;
        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            var point = new Pixel((int)Math.Round(from.X + dx * t), (int)Math.Round(from.Y + dy * t));
            if (!allowed(point))
                return false;
        }
        return true;
    }
}
