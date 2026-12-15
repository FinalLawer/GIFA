namespace Gifa.Bearing;

internal readonly record struct MapCircle(double X, double Y, double Radius, double Score)
{
    // Coordinates are fractions of the square source patch, measured from its outer edges.
    internal BearingRoi Roi(int side, int width, int height) =>
        new(X * side / width, Y * side / height, Radius * side / width);
    internal MarkerPlacement Placement(int left, int top, int side) =>
        new(left + (int)Math.Round(X * side), top + (int)Math.Round(Y * side), (int)Math.Round(Radius * side));
}

internal static class MapLocator
{
    private static readonly (double X, double Y)[] Rays = Enumerable.Range(0, 96)
        .Select(i => Math.SinCos(Math.Tau * (i + .5) / 96)).ToArray();

    // A cyan component alone could be an icon. Look for a common radial boundary
    // around it across the quadrants, allowing a cropped rim and compass labels.
    internal static MapCircle? Locate(RgbaSquare image, string? authorLayout = null)
    {
        int n = Math.Min(256, image.Edge);
        if (n < 90) return null;
        var cyan = new bool[n * n];
        var pixels = new int[n * n];
        var rgb = image.Pixels;
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                int pos = image.At((int)((x + .5) * image.Edge / n), (int)((y + .5) * image.Edge / n));
                int r = rgb[pos], g = rgb[pos + 1], b = rgb[pos + 2];
                cyan[y * n + x] = g >= 130 && b >= 150 && Math.Min(g, b) - r >= 65 && b >= g - 30;
                pixels[y * n + x] = (r << 16) | (g << 8) | b;
            }
        if (authorLayout is "builtin" or "pangolin")
            return AuthorCircle(pixels, cyan, n, authorLayout == "pangolin");
        var queue = new int[n * n];
        var seeds = new List<(double X, double Y, double D)>();
        for (int i = 0; i < cyan.Length; i++)
        {
            if (!cyan[i]) continue;
            queue[0] = i;
            cyan[i] = false;
            int count = 1, left = n, right = 0, top = n, bottom = 0;
            for (int j = 0; j < count; j++)
            {
                int x = queue[j] % n, y = queue[j] / n;
                left = Math.Min(x, left); right = Math.Max(x, right);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                for (int row = Math.Max(0, y - 1); row <= Math.Min(n - 1, y + 1); row++)
                    for (int col = Math.Max(0, x - 1); col <= Math.Min(n - 1, x + 1); col++)
                    {
                        int next = row * n + col;
                        if (!cyan[next]) continue;
                        cyan[next] = false;
                        queue[count++] = next;
                    }
            }
            int w = right - left + 1, h = bottom - top + 1;
            double d = Math.Max(w, h), cx = (left + right + 1) * .5, cy = (top + bottom + 1) * .5;
            if (count < 8 || d < n * .018 || d > n * .21 || Math.Min(w, h) < .45 * d ||
                count < .21 * w * h || cx < n * .09 || cy < n * .09 || cx > n * .82 || cy > n * .82) continue;
            seeds.Add((cx, cy, d));
        }
        var candidates = new List<MapCircle>();
        foreach (var seed in seeds.OrderByDescending(s => s.D).Take(10))
        {
            MapCircle best = default;
            int shift = (int)Math.Clamp(seed.D * .18, 1, 5);
            int lo = (int)Math.Max(n * .085, seed.D * 2.3), hi = (int)Math.Min(n * .50, seed.D * 8.5);
            for (int radius = lo; radius <= hi; radius++)
                for (int dx = -shift; dx <= shift; dx += Math.Max(1, shift))
                    for (int dy = -shift; dy <= shift; dy += Math.Max(1, shift))
                    {
                        double x = seed.X + dx, y = seed.Y + dy;
                        double score = Ring(pixels, n, x, y, radius);
                        if (score > best.Score) best = new(x, y, radius, score);
                    }
            if (best.Score < .27) continue;
            var coarse = best;
            for (double x = coarse.X - 2; x <= coarse.X + 2; x += .5)
                for (double y = coarse.Y - 2; y <= coarse.Y + 2; y += .5)
                    for (double r = coarse.Radius - 2; r <= coarse.Radius + 2; r += .5)
                    {
                        double score = Ring(pixels, n, x, y, r);
                        if (score > best.Score) best = new(x, y, r, score);
                    }
            if (best.Score >= .34) candidates.Add(new(best.X / n, best.Y / n, best.Radius / n, best.Score));
        }
        if (candidates.Count == 0) return null;
        var first = candidates.MaxBy(c => c.Score);
        if (candidates.Any(c => c.Score > first.Score - .06 && !Near(first, c))) return null;
        return first;
    }

    // Enlarged map in the two guide formats. During intros the game HUD may
    // remain visible beneath the compass labels. It must not become the layout.
    private static MapCircle? AuthorCircle(int[] pixels, bool[] cyan, int n, bool pangolin)
    {
        double x0 = (pangolin ? .393 : .420) * n, y0 = (pangolin ? .420 : .403) * n;
        double r0 = (pangolin ? .400 : .431) * n;
        double best = 0;
        MapCircle? match = null;
        var stride = Math.Max(1, (int)Math.Round(n / 128d));
        int reach = (int)Math.Round(.035 * n);
        int limit = (int)Math.Ceiling(.024 * n);
        int[] integral = new int[(n + 1) * (n + 1)];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                int index = (y + 1) * (n + 1) + x + 1;
                integral[index] = (cyan[y * n + x] ? 1 : 0) + integral[index - 1] + integral[index - n - 1] - integral[index - n - 2];
            }
        for (int dx = -limit; dx <= limit; dx += stride)
            for (int dy = -limit; dy <= limit; dy += stride)
            {
                int x = (int)Math.Round(x0) + dx, y = (int)Math.Round(y0) + dy;
                int bands = (y - reach) * (n + 1), bottom = (y + reach) * (n + 1);
                int count = integral[bottom + x + reach] - integral[bottom + x - reach] - integral[bands + x + reach] + integral[bands + x - reach];
                if (count < reach * reach * .4) continue;
                for (int dr = -limit; dr <= limit; dr++)
                {
                    double radius = Math.Round(r0) + dr;
                    var score = Ring(pixels, n, x, y, radius);
                    // A cropped arc can fit several adjacent radii. Prefer the expected
                    // center when their contrast is comparable.
                    double rank = score - (dx * dx + dy * dy + dr * dr) * .0018 * 256 * 256 / (n * n);
                    if (score < .34 || rank <= best) continue;
                    best = rank;
                    match = new((double)x / n, (double)y / n, radius / n, score);
                }
            }
        return match is { Score: >= .34 } ? match : null;
    }

    // Same sampling grid, directional coverage and contrast as the free search.
    // Require evidence at the saved radius, never accept an icon alone.
    internal static double CalibratedRimScore(RgbaSquare frame, MapCircle saved, out bool distinctWeakRim)
    {
        distinctWeakRim = false;
        int n = Math.Min(256, frame.Edge);
        if (n < 90 || saved.Radius*n < 10) return 0;
        var pixels = new int[n*n];
        var rgb = frame.Pixels;
        for (int y=0; y<n; y++)
        for (int x=0; x<n; x++)
        {
            int i=frame.At((int)((x+.5)*frame.Edge/n),(int)((y+.5)*frame.Edge/n));
            pixels[y*n+x] = (rgb[i]<<16) | (rgb[i+1]<<8) | rgb[i+2];
        }
        double cx = saved.X*n, cy = saved.Y*n, r = saved.Radius*n;
        double score = Ring(pixels,n,cx,cy,r);
        if (score is >= .34 and < .43)
        {
            // A textured background can score on many concentric circles.
            // Probe beyond Ring's outermost taps and require the same margin
            // used to disambiguate competing circles in Locate.
            double gap = 4 * RingOffset(r);
            distinctWeakRim = Ring(pixels,n,cx,cy,r-gap) <= score-.06 &&
                Ring(pixels,n,cx,cy,r+gap) <= score-.06;
        }
        return score;
    }

    private static double RingOffset(double radius) => Math.Clamp(radius*.022,1.25,2.5);

    private static int Difference(int a, int b) => Math.Max(Math.Abs((a >> 16) - (b >> 16)),
        Math.Max(Math.Abs((a & 255) - (b & 255)), Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255))));

    private static double Ring(int[] rgb, int n, double x, double y, double r)
    {
        int hits = 0, valid = 0, total = 0;
        Span<int> parts = stackalloc int[4];
        parts.Clear();
        double offset=RingOffset(r);
        for (int i = 0; i < Rays.Length; i++)
        {
            var (u, v) = Rays[i];
            double px = x + u * r, py = y + v * r, dx = u * offset, dy = v * offset;
            if (px < 3 * offset || py < 3 * offset || px >= n - 3 * offset || py >= n - 3 * offset) continue;
            valid++;
            int a = rgb[(int)(py - dy) * n + (int)(px - dx)], b = rgb[(int)(py + dy) * n + (int)(px + dx)];
            int mid = rgb[(int)py * n + (int)px];
            int edge = Math.Max(Difference(a, b), Math.Min(Difference(a, mid), Difference(b, mid)));
            int side = Difference(a, rgb[(int)(py - 3 * dy) * n + (int)(px - 3 * dx)]) +
                Difference(b, rgb[(int)(py + 3 * dy) * n + (int)(px + 3 * dx)]);
            int signal = edge - side / 4;
            if (signal < 21) continue;
            hits++; parts[i / 24]++;
            total += Math.Min(80, signal);
        }
        if (valid < 46 || hits < valid * .34 || (parts[0] >= 4 ? 1 : 0) + (parts[1] >= 4 ? 1 : 0) + (parts[2] >= 4 ? 1 : 0) + (parts[3] >= 4 ? 1 : 0) < 3) return 0;
        return (hits * .45 + total * .55 / 80) / valid;
    }

    internal static MapCircle? Consensus(MapCircle[] maps, bool playing)
    {
        if (maps.Length == 0) return null;
        if (!playing) return maps[0].Score >= .43 ? maps[0] : null;
        var best = maps.OrderByDescending(m => maps.Count(other => Near(m, other))).ThenByDescending(m => m.Score).First();
        var count = maps.Count(other => Near(best, other));
        return count >= 2 && count * 2 > maps.Length ? best : null;
    }

    internal static bool Near(MapCircle a, MapCircle b) =>
        Math.Abs(a.X - b.X) < .024 && Math.Abs(a.Y - b.Y) < .024 && Math.Abs(a.Radius - b.Radius) < .035;
}
