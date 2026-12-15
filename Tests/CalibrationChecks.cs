using System;
using System.IO;
using Gifa.Core;
using System.Linq;
using Gifa.Bearing;
namespace Gifa;

internal static class CalibrationChecks
{
    internal static void Run()
    {
        Tests.CaptureChecks.Run();
        var run = new GameExit();
        Check(!run.Observe(false) && !run.Observe(false), "independent playback");
        Check(!run.Observe(true) && !run.Observe(true) && !run.Observe(false) && !run.Observe(true), "still running / brief absence");
        Check(!run.Observe(false) && !run.Observe(null) && !run.Observe(false) && run.Observe(false), "unknown resets missing samples");
        Check(!run.Observe(false) && !run.Observe(false), "manual restore stays visible");
        run.Observe(true);
        run.Observe(false);
        run.Reset();
        Check(!run.Observe(false), "watch reset");
        var b = new DisplayTarget("B", "screen", new(-1920, 0, 1920, 1080), false);
        Check(!BearingLayer.MatchesScreen(b, [b with { Id = "C" }], "dual") &&
            !BearingLayer.MatchesScreen(null, [b], "dual") && BearingLayer.MatchesScreen(null, [b], "single"), "display identity");
        var circle = new MapCircle(.42, .40, .25, .8);
        var other = circle with { X = .65 };
        Check(MapLocator.Consensus([circle], true) == null && MapLocator.Consensus([circle, other], true) == null &&
            MapLocator.Consensus([circle, circle, other], true) == circle && MapLocator.Consensus([circle], false) == circle &&
            MapLocator.Consensus([circle with { Score = .35 }], false) == null, "reject unstable or weak maps");
        Check(circle.Placement(-1920, 10, 400) == new MarkerPlacement(-1752, 170, 100), "negative monitor mapping");
        var roi = circle.Roi(400, 1600, 800);
        Check(roi == new BearingRoi(.105, .2, .0625), "video coordinates");
        foreach (int side in new[] { 160, 256, 410, 547, 820 })
        {
            var bytes = new byte[side * side * 4];
            for (int y = 0; y < side; y++)
                for (int x = 0; x < side; x++)
                {
                    double dx = (x + .5) / side - .40, dy = (y + .5) / side - .34;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    byte value = d < .25 ? (byte)140 : (byte)39;
                    int offset = 4 * (y * side + x);
                    bytes[offset] = value;
                    bytes[offset + 1] = bytes[offset + 2] = d < .031 ? (byte)248 : value;
                    bytes[offset + 3] = 255;
                }
            var map = MapLocator.Locate(new RgbaSquare(bytes, side));
            Check(map is { } m && Math.Abs(m.X - .40) < .016 && Math.Abs(m.Y - .34) < .016 &&
                Math.Abs(m.Radius - .25) < .016, "game HUD at " + side);
            Check(MapLocator.Locate(new RgbaSquare(bytes, side), "pangolin") == null, "reject small intro HUD");
            Array.Fill(bytes, (byte)0);
            Check(MapLocator.Locate(new RgbaSquare(bytes, side)) == null, "blank");
        }
        Console.WriteLine("PASS capture guard, game exit, consent and map geometry checks");
        int eligible = 0, found = 0, strong = 0, negatives = 0, count = 0;
        if (Environment.GetEnvironmentVariable("GIFA_SAMPLE_DIR") is string dir)
            foreach (var path in Directory.EnumerateFiles(dir, "BV*-sample.json?*"))
            {
                var data = File.ReadAllBytes(path);
                if (data.Length != 256 * 256 * 4) continue;
                var result = MapLocator.Locate(new RgbaSquare(data, 256), Path.GetFileName(path).StartsWith("BV1g") ? "pangolin" : "builtin");
                string video = Path.GetFileName(path)[..12];
                int t = int.Parse(path.Split(".json")[^1]);
                bool expected = video switch
                {
                    "BV143411e7Wk" or "BV1gNZMYREG8" => t != 4,
                    "BV1KZ4y1Z7tJ" => t is not (4 or 18 or 60 or 100),
                    "BV1gT421z7dE" => t >= 82,
                    _ => false
                };
                count++;
                if (!expected) { Check(result == null, "unexpected " + path); negatives++; continue; }
                eligible++;
                if (result is not { } r) { Console.WriteLine("abstain " + Path.GetFileName(path)); continue; }
                found++;
                if (r.Score >= .43) strong++;
                double cx = video.StartsWith("BV1g") ? 101 : 107;
                double cy = video == "BV1gT421z7dE" ? 109 : video == "BV1gNZMYREG8" ? 105 : 103;
                Check(Math.Abs(r.X * 256 - cx) <= 8 && Math.Abs(r.Y * 256 - cy) <= 8 &&
                    Math.Abs(r.Radius * 256 - (video.StartsWith("BV1g") ? 102 : 110)) <= 8, "outside reference " + path);
                Console.WriteLine($"{video} {t} {r.X * 256:F1} {r.Y * 256:F1} {r.Radius * 256:F1} {r.Score:F3}");
            }
        if (count > 0)
        {
            Console.WriteLine($"Samples {count}, found {found}/{eligible}, strong {strong}, negatives {negatives}");
            Check(count == 40 && eligible == 30 && found >= 27 && negatives == 10, "sample coverage");
        }
    }
    private static void Check(bool pass, string reason)
    {
        if (!pass) throw new InvalidOperationException(reason);
    }
}
