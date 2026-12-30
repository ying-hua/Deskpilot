namespace DeskPilot;

internal static class RandomMotion
{
    internal const int DefaultSegments = 5, MinSegments = 2, MaxSegments = 8, LimitMs = 15000;

    internal static IReadOnlyList<IReadOnlyList<Waypoint>> Plan(Bounds window, Bounds screen, Pixel start,
        int segments, Func<Pixel, bool> allowed, Random random)
    {
        if (segments is < MinSegments or > MaxSegments)
            throw Refusal.Request();
        var left = Math.Max(window.X, screen.X);
        var top = Math.Max(window.Y, screen.Y);
        var width = checked((int)(Math.Min((long)window.X + window.Width, (long)screen.X + screen.Width) - left));
        var height = checked((int)(Math.Min((long)window.Y + window.Height, (long)screen.Y + screen.Height) - top));
        if (Math.Min(width, height) < 200 || Math.Max(width, height) < 320 || !allowed(start))
            throw PointerPath.Unsafe();

        var diagonal = Math.Sqrt((double)width * width + (double)height * height);
        var marginX = (int)Math.Ceiling(width * 0.06);
        var marginY = (int)Math.Ceiling(height * 0.06);
        var minX = left + marginX;
        var minY = top + marginY;
        var maxX = left + width - 1 - marginX;
        var maxY = top + height - 1 - marginY;
        var speeds = Speeds(segments, random);
        var routes = new List<IReadOnlyList<Waypoint>>(segments);
        var remaining = 8 * segments;

        // Backtrack only during preflight, within a single budget across all legs.
        bool Extend(Pixel from, Pixel low, Pixel high, double previousTurn)
        {
            var index = routes.Count;
            if (index == segments)
                return true;
            var previous = index == 0 ? start : routes[^1][0].Position;
            var previousX = (double)from.X - previous.X;
            var previousY = (double)from.Y - previous.Y;
            // A cursor already near an edge may enter the inset, but must not move closer to that edge.
            bool Inside(Pixel p) =>
                p.X >= Math.Min(from.X, minX) && p.X <= Math.Max(from.X, maxX) &&
                p.Y >= Math.Min(from.Y, minY) && p.Y <= Math.Max(from.Y, maxY) && allowed(p);

            var candidates = 0;
            for (var attempt = 0; attempt < 128 && candidates < 8 && remaining > 0; attempt++)
            {
                var to = new Pixel(random.Next(minX, maxX + 1), random.Next(minY, maxY + 1));
                var dx = (double)to.X - from.X;
                var dy = (double)to.Y - from.Y;
                var distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance < diagonal * 0.35)
                    continue;
                var turn = index == 0 ? 0 : double.RadiansToDegrees(Math.Atan2(
                    Math.Abs(previousX * dy - previousY * dx), previousX * dx + previousY * dy));
                if (index > 0 && (turn is < 60 or > 165 || Math.Abs(turn - previousTurn) < 12))
                    continue;
                var lower = new Pixel(Math.Min(low.X, to.X), Math.Min(low.Y, to.Y));
                var upper = new Pixel(Math.Max(high.X, to.X), Math.Max(high.Y, to.Y));
                if (index == segments - 1 && (upper.X - lower.X < 0.40 * width || upper.Y - lower.Y < 0.35 * height))
                    continue;

                candidates++;
                remaining--;
                var duration = (int)Math.Round(1000 * distance / (diagonal * speeds[index]));
                if (PointerPath.TryPlan(from, to, Inside, random, duration) is not { } leg)
                    continue;
                routes.Add(leg);
                if (Extend(to, lower, upper, turn))
                    return true;
                routes.RemoveAt(index);
            }
            return false;
        }
        return Extend(start, start, start, 0) ? routes : throw PointerPath.Unsafe();
    }

    private static double[] Speeds(int segments, Random random)
    {
        // Each group visits all three speed bands (window diagonals per second), in a random order.
        double[] bands = [0.65, 1.05, 1.70];
        var speeds = new double[segments];
        for (var i = 0; i < segments; i++)
        {
            if (i % bands.Length == 0)
            {
                var last = bands[^1];
                random.Shuffle(bands);
                if (i > 0 && bands[0] == last)
                    (bands[0], bands[1]) = (bands[1], bands[0]);
            }
            speeds[i] = bands[i % bands.Length] * (0.92 + 0.16 * random.NextDouble());
        }
        return speeds;
    }
}
