using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Gifa.Bearing;

namespace Gifa.Tests;

internal static class FollowMatchChecks
{
    private const int Side = 160, Bytes = Side * Side;

    private static void Check(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException("Follow matcher: " + reason);
    }

    internal static void Run()
    {
        // Look at a fixed world from independently specified player and guide centres.
        var world = new byte[256 * 256];
        new Random(7789).NextBytes(world);
        byte[] View(int dx, int dy)
        {
            var patch = new byte[Bytes];
            for (int y = 0; y < Side; y++)
            for (int x = 0; x < Side; x++)
            {
                double u = x - 79.5, v = y - 79.5;
                if (u*u + v*v is < 232 or > 3894 ||
                    (Math.Min(Math.Abs(u), Math.Abs(v)) < 17.6 && Math.Max(Math.Abs(u), Math.Abs(v)) > 48)) continue;
                patch[y * Side + x] = (byte)(10 + world[(48 + y + dy) * 256 + 48 + x + dx] % 230);
            }
            return patch;
        }

        var game = View(0, 0);
        // After excluding 4 px around holes this mask overlaps in 4096 pixels at
        // dy=-20, 3972 at -21 and 3726 at -23. The minimum is 4000, even for exact copies.
        foreach (var (x, y) in new[] { (0, 0), (13, -7), (-11, 5), (4, 3), (0, -20) })
        {
            var result = FollowMatcher.Match(game, View(x, y));
            Check(result is { } hit && hit.X == x && hit.Y == y && hit.Score > .99,
                $"guide at ({x},{y}), got {result}");
        }
        Check(FollowMatcher.Match(game, View(0, -21)) == null &&
            FollowMatcher.Match(game, View(0, -23)) == null, "reject insufficient overlap");

        var flat = game.Select(p => (byte)(p == 0 ? 0 : 90)).ToArray();
        var stripes = game.Select((p,i) => (byte)(p == 0 ? 0 : i % 8 < 4 ? 30 : 170)).ToArray();
        Check(FollowMatcher.Match(flat, flat) == null, "reject flat terrain");
        Check(FollowMatcher.Match(stripes, stripes) == null, "reject repeated stripes");
        Check(FollowMatcher.Match([], game) == null, "reject malformed patch");
        Check(FollowMatcher.Match(game, new byte[Bytes]) == null, "reject absent terrain");

        var bank = new FollowMatcher();
        bank.Add(1, game);
        bank.Add(30, View(13, -7));
        bank.Add(45, View(4, 3));
        bank.Add(45.1, game);
        bank.Add(130, game);
        bank.Add(145, game);
        var suggestions = bank.Suggest(game, 132, default);
        Check(suggestions.Length == 1 && suggestions[0] is { Seconds: 45, Distance: 5, Score: > .99 },
            "only past, non-expired, sampled, close positions with meaningful rewind");
        Check(bank.Suggest(game, 266, default).Length == 0 && bank.Suggest(flat, 150, default).Length == 0,
            "age at query time and reject uninformative query");
        try
        {
            bank.Suggest(game, 150, new CancellationToken(true));
            throw new InvalidOperationException("Follow search ignored cancellation");
        }
        catch (OperationCanceledException) { }

        var repeated = new FollowMatcher();
        for (int t = 0; t < 120; t++) repeated.Add(t, game);
        var watch = Stopwatch.StartNew();
        var selected = repeated.Suggest(game, 120, default);
        watch.Stop();
        Check(selected.Select(v => v.Seconds).SequenceEqual(new double[] { 117, 107, 97 }),
            "bounded, separated suggestions with recent tie break");
        Console.WriteLine($"PASS follow displacement, rejection and history, 120 repeated frames in {watch.Elapsed.TotalMilliseconds:F1} ms");
    }

    // Optional offline replay. Matching a pair measures coverage, not correctness of guide time.
    internal static void RunPairs(string root)
    {
        byte[] Read(int part) => File.ReadAllBytes(Path.Combine(root, $"P{part}", "pairs.gray"));
        var p13 = Read(13);
        var p14 = Read(14);
        Check(p13.Length == 199 * 2 * Bytes && p14.Length == 121 * 2 * Bytes, "P13/P14 pair lengths");
        Compare(13, p13, p14);
        Compare(14, p14, p13);
    }

    private static void Compare(int part, byte[] pairs, byte[] controls)
    {
        int count = pairs.Length / (2 * Bytes), accepted = 0, cross = 0;
        var times = new double[count];
        var bank = new FollowMatcher();
        for (int i = 0; i < count; i++)
        {
            var game = pairs.AsSpan(2 * i * Bytes, Bytes).ToArray();
            var guide = pairs.AsSpan((2 * i + 1) * Bytes, Bytes).ToArray();
            var other = controls.AsSpan((2 * i * Bytes) % controls.Length + Bytes, Bytes).ToArray();
            long start = Stopwatch.GetTimestamp();
            if (FollowMatcher.Match(game, guide) != null) accepted++;
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (FollowMatcher.Match(game, other) != null) cross++;
            bank.Add(i, guide);
        }
        // Use sample indexes as synthetic seconds solely for a bounded query timing.
        var last = pairs.AsSpan(pairs.Length - 2 * Bytes, Bytes).ToArray();
        var watch = Stopwatch.StartNew();
        var hits = bank.Suggest(last, count, default);
        watch.Stop();
        Array.Sort(times);
        Console.WriteLine($"P{part} accepted {accepted}/{count}, cross {cross}/{count}, Match p50 {times[count / 2]:F2} ms p95 {times[count * 95 / 100]:F2} ms, 120-frame synthetic clock Suggest {watch.Elapsed.TotalMilliseconds:F1} ms ({hits.Length} results)");
        Check(cross == 0 && accepted > 0, $"P{part} positive and negative controls");
    }
}
