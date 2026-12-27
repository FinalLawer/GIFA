namespace Gifa.Bearing;

// Offsets in the common 96px crop, positive right and down.
internal readonly record struct MapOffset(int X, int Y);

internal sealed class MapMatcher
{
    private const int N = BearingFrame.Edge;
    private const int Limit = 48;
    private readonly record struct Gradient(float X, float Y, float Energy);
    private readonly Gradient[] video = new Gradient[N * N], game = new Gradient[N * N];
    private static readonly double[] Scales = [1, .95, 1.05, .90, 1.10, .85, .80];
    private int preferredScale;
    private readonly int[] gray = new int[N * N];
    private readonly List<(MapOffset Shift, double Score)> candidates = new();

    internal double Confidence { get; private set; }
    internal double Scale { get; private set; }
    internal bool Ambiguous { get; private set; }

    internal MapOffset? Match(RgbaSquare source, RgbaSquare target)
    {
        Confidence = 0;
        Scale = 1;
        Ambiguous = false;
        if (source.Edge != N || target.Edge != N) return null;
        Prepare(target, game);
        candidates.Clear();
        var best = new MapOffset();
        // Try the last accepted zoom first. Never reuse its position or score.
        for (int i = -1; i < Scales.Length; i++)
        {
            if (i == preferredScale) continue;
            var scale = Scales[i < 0 ? preferredScale : i];
            Prepare(source, video, scale);
            var (shift, score) = Search();
            if (score > Confidence) (best, Confidence, Scale) = (shift, score, scale);
            if (score >= .60) break;
        }
        if (Confidence < .43) return null;
        foreach (var (other, score) in candidates)
        {
            var dx = best.X - other.X;
            var dy = best.Y - other.Y;
            if (dx * dx + dy * dy >= 36 && score >= Confidence - .08)
            {
                Ambiguous = true;
                return null;
            }
        }
        preferredScale = Array.IndexOf(Scales, Scale);
        return best;
    }

    private (MapOffset Shift, double Score) Search()
    {
        var best = new MapOffset();
        double peak = 0;
        for (int y = -Limit; y <= Limit; y += 2)
        for (int x = -Limit; x <= Limit; x += 2)
        {
            if (x * x + y * y > Limit * Limit) continue;
            var score = Score(x, y, 3);
            if (score <= 0) continue;
            candidates.Add((new(x, y), score));
            if (score > peak) (best, peak) = (new(x, y), score);
        }
        if (peak < .28) return default;
        var coarse = best;
        peak = 0;
        for (int y = coarse.Y - 2; y <= coarse.Y + 2; y++)
        for (int x = coarse.X - 2; x <= coarse.X + 2; x++)
        {
            if (x * x + y * y > Limit * Limit) continue;
            var score = Score(x, y, 1);
            if (score > peak) (best, peak) = (new(x, y), score);
        }
        return (best, peak);
    }

    private void Prepare(RgbaSquare frame, Gradient[] output, double scale = 1)
    {
        var pixels = frame.Pixels;
        // Resample around the video centre so offsets stay in game pixels.
        Span<int> axis = stackalloc int[N];
        const double center = (N - 1) / 2d;
        for (int i = 0; i < N; i++) axis[i] = (int)Math.Round((i - center) / scale + center);
        for (int y = 0; y < N; y++)
        for (int x = 0; x < N; x++)
        {
            var i = y * N + x;
            gray[i] = -1;
            if ((uint)axis[x] >= N || (uint)axis[y] >= N) continue;
            var p = frame.At(axis[x], axis[y]);
            int r = pixels[p], g = pixels[p + 1], b = pixels[p + 2];
            // White labels, red overlays and dark outlines differ between maps.
            if (Math.Min(r, Math.Min(g, b)) > 216 || r > g + 55 || b > g + 65 ||
                Math.Max(r, Math.Max(g, b)) < 36) continue;
            gray[i] = (r + 2 * g + b) / 4;
        }
        // Ignore the character and map border. Cap contrast so HUD icons cannot dominate.
        for (int y = 0; y < N; y++)
        for (int x = 0; x < N; x++)
        {
            var i = y * N + x;
            var dx = axis[x] - center;
            var dy = axis[y] - center;
            var r2 = dx * dx + dy * dy;
            if (x < 2 || y < 2 || x >= N - 2 || y >= N - 2 || r2 is < 121 or > 2116 ||
                gray[i] < 0 || gray[i + 2] < 0 || gray[i - 2] < 0 || gray[i + 2 * N] < 0 || gray[i - 2 * N] < 0)
            {
                output[i] = new(0, 0, -1);
                continue;
            }
            float gx = gray[i + 2] - gray[i - 2], gy = gray[i + 2 * N] - gray[i - 2 * N];
            var divisor = Math.Max(1, MathF.Sqrt(gx * gx + gy * gy) / 32);
            gx /= divisor;
            gy /= divisor;
            output[i] = new(gx, gy, gx * gx + gy * gy);
        }
    }

    // A landmark at v in the video appears at v + shift in the game.
    // The same shift therefore maps the video centre to the guide's position.
    private double Score(int dx, int dy, int step)
    {
        int count = 0, offset = dy * N + dx;
        double dot = 0, a = 0, b = 0;
        int endX = Math.Min(N, N - dx), endY = Math.Min(N, N - dy);
        for (int y = Math.Max(0, -dy); y < endY; y += step)
        for (int x = Math.Max(0, -dx); x < endX; x += step)
        {
            var i = y * N + x;
            var v = video[i];
            var g = game[i + offset];
            if (v.Energy < 0 || g.Energy < 0) continue;
            count++;
            dot += v.X * g.X + v.Y * g.Y;
            a += v.Energy;
            b += g.Energy;
        }
        if (count * step * step < 950 || Math.Min(a, b) < count * 55) return 0;
        return dot / Math.Sqrt(a * b);
    }
}
