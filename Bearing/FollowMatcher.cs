using System;
using System.Collections.Generic;
using System.Threading;

namespace Gifa.Bearing;

// One serial worker per playback segment. Only the guide's filtered terrain is retained.
internal sealed class FollowMatcher
{
    private const int Side = 160, Scale = 4, Small = Side / Scale;
    private const sbyte Mask = sbyte.MinValue;
    private const int Window = 120;
    private sealed record Patch(sbyte[] Full, sbyte[] Coarse);
    private readonly List<(double Seconds, Patch Guide)> history = new();

    internal int Count => history.Count;

    internal bool HasEarlier(double position) =>
        history.Exists(item => position-item.Seconds is >= 3 and <= Window);

    public static (double X, double Y, double Score)? Match(byte[] game, byte[] guide)
        => Match(game,guide,out _);

    internal static (double X, double Y, double Score)? Match(byte[] game, byte[] guide, out double? peak)
    {
        peak=null;
        if (Prepare(game) is not { } a || Prepare(guide) is not { } b) return null;
        return Locate(a,b,false,out peak);
    }

    public void Add(double seconds, byte[] guide)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return;
        if (history.Count > 0 && seconds - history[^1].Seconds < 1) return;
        history.RemoveAll(h => seconds - h.Seconds > Window);
        if (Prepare(guide) is { } patch)
        {
            if (history.Count >= Window) history.RemoveAt(0);
            history.Add((seconds, patch));
        }
    }

    public (double Seconds, double Score, double Distance)[] Suggest(byte[] game, double current,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(current) || current < 3 || Prepare(game) is not { } query) return [];
        var candidates = new List<(double Seconds, double Score, double Distance)>();
        foreach (var (seconds, guide) in history)
        {
            token.ThrowIfCancellationRequested();
            if (current - seconds is < 3 or > Window) continue;
            if (Locate(query, guide, true, out _) is not { } hit) continue;
            double distance = Math.Sqrt(hit.X * hit.X + hit.Y * hit.Y);
            if (distance <= 10) candidates.Add((seconds, hit.Score, distance));
        }
        token.ThrowIfCancellationRequested();
        candidates.Sort((a, b) =>
        {
            int rank = (b.Score - .02 * b.Distance).CompareTo(a.Score - .02 * a.Distance);
            return rank != 0 ? rank : b.Seconds.CompareTo(a.Seconds);
        });
        var result = new List<(double Seconds, double Score, double Distance)>(3);
        foreach (var item in candidates)
        {
            if (result.Exists(other => Math.Abs(item.Seconds - other.Seconds) < 10)) continue;
            result.Add(item);
            if (result.Count == 3) break;
        }
        return result.ToArray();
    }

    private static Patch? Prepare(byte[] image)
    {
        if (image?.Length != Side * Side) return null;
        // Integral images for constant-time box filters. Reject the entire neighbourhood
        // when it touches the masked avatar, compass lettering or map edge.
        const int stride = Side + 1;
        var sums = new int[stride * stride];
        var missing = new ushort[stride * stride];
        for (int y = 0; y < Side; y++)
        {
            int row = 0, holes = 0;
            for (int x = 0; x < Side; x++)
            {
                byte value = image[y * Side + x];
                row += value;
                if (value == 0) holes++;
                int i = (y + 1) * stride + x + 1;
                sums[i] = sums[i - stride] + row;
                missing[i] = (ushort)(missing[i - stride] + holes);
            }
        }
        int Sum(int start, int width)
        {
            int end = start + width * stride;
            return sums[end + width] - sums[end] - sums[start + width] + sums[start];
        }

        var full = new sbyte[Side * Side];
        Array.Fill(full, Mask);
        int valid = 0, textured = 0;
        for (int y = 4; y < Side - 4; y++)
        for (int x = 4; x < Side - 4; x++)
        {
            int i = (y - 4) * stride + x - 4, j = i + 9 * stride;
            if (missing[j + 9] - missing[j] != missing[i + 9] - missing[i]) continue;
            // Remove local brightness and clip very bright icons before correlating.
            int contrast = 9 * Sum(i + 3 * stride + 3, 3) - Sum(i, 9);
            int value = Math.Clamp((int)Math.Round(contrast / 81.0), -32, 32);
            full[y * Side + x] = (sbyte)value;
            valid++;
            if (Math.Abs(value) >= 3) textured++;
        }
        if (valid < 4000 || textured * 10 < valid) return null;

        var coarse = new sbyte[Small * Small];
        for (int y = 0; y < Side; y += Scale)
        for (int x = 0; x < Side; x += Scale)
        {
            int total = 0, count = 0;
            for (int v = 0; v < Scale; v++)
            for (int u = 0; u < Scale; u++)
            {
                int value = full[(y + v) * Side + x + u];
                if (value == Mask) continue;
                total += value;
                count++;
            }
            coarse[y / Scale * Small + x / Scale] = count < 8 ? Mask :
                (sbyte)Math.Round((double)total / count);
        }
        return new Patch(full, coarse);
    }

    // Compare game[x + dx, y + dy] with guide[x, y]. A point at the guide
    // centre therefore lies (+dx, +dy) from the player on a north-up game map.
    private static double Correlation(sbyte[] game, sbyte[] guide, int side, int dx, int dy, int step)
    {
        int x0 = Math.Max(0, -dx), x1 = Math.Min(side, side - dx);
        int y0 = Math.Max(0, -dy), y1 = Math.Min(side, side - dy);
        int offset = dy * side + dx;
        int n = 0, aa = 0, bb = 0, ab = 0;
        for (int y = y0; y < y1; y += step)
        for (int i = y * side + x0, end = y * side + x1; i < end; i += step)
        {
            int a = game[i + offset], b = guide[i];
            if (a == Mask || b == Mask) continue;
            n++;
            aa += a * a;
            bb += b * b;
            ab += a * b;
        }
        int minimum = side == Small ? 220 : step == 2 ? 950 : 4000;
        if (n < minimum || aa < n || bb < n) return -1;
        return ab / Math.Sqrt((double)aa * bb);
    }

    private static (double X, double Y, double Score)? Locate(Patch game, Patch guide, bool nearby, out double? peakScore)
    {
        peakScore=null;
        // Refine two spatially distinct peaks. The history lookup searches beyond
        // the acceptance radius to avoid snapping a more distant peak to the edge.
        int radius = nearby ? 4 : 12;
        int width = radius * 2 + 1;
        Span<double> scores = stackalloc double[width * width];
        int best = 0;
        for (int i = 0; i < scores.Length; i++)
        {
            scores[i] = Correlation(game.Coarse, guide.Coarse, Small,
                i % width - radius, i / width - radius, 1);
            if (scores[i] > scores[best]) best = i;
        }
        if (scores[best] < (nearby ? .25 : .15)) return null;
        int second = -1;
        for (int i = 0; i < scores.Length; i++)
        {
            // Centres separated by at least 8 px have disjoint +/-3 refinement windows.
            if (Math.Abs(i % width - best % width) < 2 && Math.Abs(i / width - best / width) < 2) continue;
            if (scores[i] < 0) continue;
            if (second < 0 || scores[i] > scores[second]) second = i;
        }
        // On periodic terrain several shifts can tie. If the first one happens to
        // lose overlap during refinement, that cannot make the next one unique.
        if (second < 0 || scores[best] - scores[second] < .01) return null;

        (int X, int Y, double Score) Refine(int index)
        {
            int x = (index % width - radius) * Scale, y = (index / width - radius) * Scale;
            (int X, int Y, double Score) peak = (0, 0, -1);
            for (int v = y - 3; v <= y + 3; v++)
            for (int u = x - 3; u <= x + 3; u++)
            {
                double score = Correlation(game.Full, guide.Full, Side, u, v, 2);
                if (score > peak.Score) peak = (u, v, score);
            }
            if (peak.Score < 0) return peak;
            return (peak.X, peak.Y, Correlation(game.Full, guide.Full, Side, peak.X, peak.Y, 1));
        }
        var a = Refine(best);
        var b = Refine(second);
        if (b.Score > a.Score) (a, b) = (b, a);
        if (a.Score >= 0) peakScore=a.Score;
        if (a.Score < (nearby ? .60 : .50) || a.Score - b.Score < .06) return null;
        return (a.X, a.Y, a.Score);
    }
}
