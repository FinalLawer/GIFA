using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using Gifa.Bearing;

namespace Gifa.Tests;

internal static class FollowCaptureChecks
{
    internal static void Run()
    {
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException("Follow capture: " + reason);
        }

        var area = new Rectangle(-1920, -60, 320, 320);
        var placement = new MarkerPlacement(-1792, 49, 80);
        Check(MapPatch.Fits(area, placement) && !MapPatch.Fits(area, MarkerPlacement.Default) &&
            !MapPatch.Fits(area, placement with { Y = 10 }) &&
            !MapPatch.Fits(area, placement with { Radius = 49 }), "physical crop limits");
        var frame = Paint();
        var patch = MapPatch.Game(frame, area, placement);
        Check(patch is { Length: 25600 } && patch[0] == 0 && patch[80 * 160 + 80] == 0 &&
            patch[80 * 160 + 25] == 0 && patch[80 * 160 + 40] == 100 && patch[80 * 160 + 120] == 160,
            "terrain projection, avatar, rim and lettering mask");
        var joined = Paint();
        // Cyan scenery connected to the avatar defeats free component search.
        for (int x = 128; x < 202; x++)
        for (int y = 107; y < 111; y++)
        {
            int p = joined.At(x,y);
            joined.Pixels[p]=30;
            joined.Pixels[p+1]=joined.Pixels[p+2]=230;
        }
        Check(MapLocator.Locate(joined)==null &&
            MapPatch.Game(joined,area,placement,out var ok)!=null && ok=="", "calibrated rim rescues merged icon");
        Check(MapPatch.Game(joined,area,placement,out _,out var strongScore,out var strongWeak)!=null &&
            strongScore >= .43 && !strongWeak, "strong calibrated rim does not require a free search");
        Check(MapPatch.Game(Paint(marker:false),area,placement,out var absent)==null && absent.Contains("青色") &&
            MapPatch.Game(Paint(rim:false),area,placement,out var missing)==null && missing.Contains("边缘") &&
            MapPatch.Game(Paint(cyan:true),area,placement,out _) == null, "missing maps never pass by calibration alone");
        var video = frame.Crop(160, -32, -51);
        Check(MapPatch.Normalize(video) is { } guide && guide.AsSpan().SequenceEqual(patch),
            "video and game agree with a non-zero offset and padded stride");
        Check(MapPatch.Normalize(frame.Crop(156, -29, -54)) != null, "small preset offset and scale error");
        Check(MapPatch.Game(frame, area, placement with { X = -1776 }) == null &&
            MapPatch.Game(frame, area, placement with { Radius = 95 }) == null &&
            MapPatch.Game(Paint(rim: false), area, placement) == null, "stale placement or missing HUD");
        Check(MapPatch.Normalize(Paint(marker: false).Crop(160, -32, -51)) == null &&
            MapPatch.Normalize(Paint(flat: true).Crop(160, -32, -51)) == null &&
            MapPatch.Normalize(Paint(cyan: true).Crop(160, -32, -51)) == null, "cut, flat map or cyan wash");
        Check(MapPatch.Normalize(default) == null && MapPatch.Normalize(video with { Stride = int.MaxValue }) == null &&
            MapPatch.Normalize(video with { Offset = -1 }) == null &&
            MapPatch.Normalize(new RgbaSquare(new byte[102399], 160)) == null, "invalid buffer");

        var crop = new Rectangle(0, 0, 547, 547);
        var saved = new MarkerPlacement(223, 163, 132);
        var partial = FaintMap();
        Check(MapLocator.Locate(partial) is { } calibrated && calibrated.Placement(0,0,547) == saved &&
            Math.Abs(calibrated.Score - .40083333) < .00001, "partially obscured game map can be calibrated");
        Check(MapPatch.Game(partial,crop,saved,out var strict) == null && strict.Contains("边缘"),
            "callers without terrain confirmation still require strong rim");
        Check(MapPatch.Game(partial,crop,saved,out var issue,out var score,out var weak) is { Length: 25600 } &&
            issue == "" && weak && score is >= .34 and < .43, "partial rim yields a candidate only");

        bool Reject(RgbaSquare image) =>
            MapPatch.Game(image,crop,saved,out var reason,out _,out var candidate) == null &&
            reason.Length > 0 && !candidate;
        Check(Reject(FaintMap(marker:false)) && Reject(FaintMap(texture:false)),
            "weak rim needs both the central arrow and terrain");
        Check(Reject(FaintMap(radius:0)) && Reject(FaintMap(hidden:165)) && Reject(FaintMap(doubleRing:true)),
            "icon on menu, insufficient arc or concentric decoration");
        Check(Reject(FaintMap(shift:10)) && Reject(FaintMap(radius:140)),
            "a nearby weak circle alone cannot override a stale saved center or radius");

        bool Fresh(TimeSpan? stamp) => FollowCapture.Fresh(stamp, Stopwatch.Frequency, 2 * Stopwatch.Frequency);
        Check(Fresh(TimeSpan.FromSeconds(1.5)) && !Fresh(TimeSpan.FromSeconds(.9)) &&
            !Fresh(TimeSpan.FromSeconds(2.1)) && !Fresh(null), "stale, future or missing frame time");
        // Both paths must stop before querying or capturing any real window.
        using var capture = new FollowCapture();
        var cancelled = new CancellationToken(true);
        try
        {
            capture.Read(0, placement, area, cancelled);
            throw new InvalidOperationException("Cancelled follow read succeeded");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancelled) { }
        capture.Dispose();
        Check(capture.Read(0, placement, area, default) == null && capture.RimScore == 0 && !capture.WeakRim,
            "disposed reader");
        Console.WriteLine("PASS calibrated follow capture, freshness and MapPair projection");
    }

    // 2560 x 1440 game crop. The unoccluded arc differs from the background
    // by only 22 levels, with terrain confined to the inside of the disc.
    private static RgbaSquare FaintMap(int radius = 132, int shift = 0, int hidden = 120,
        bool marker = true, bool texture = true, bool doubleRing = false)
    {
        var frame = new RgbaSquare(new byte[547 * 547 * 4], 547);
        for (int y = 0; y < 547; y++)
        for (int x = 0; x < 547; x++)
        {
            double dx = x + .5 - 223 - shift, dy = y + .5 - 163;
            double d2 = dx*dx + dy*dy;
            bool visible = d2 < 110*110 || Math.Atan2(dy,dx)*180/Math.PI < 180-hidden;
            bool inside = d2 < radius*radius || (doubleRing && d2 >= 144*144);
            byte gray = (byte)(visible && inside ? 120 : 142);
            if (texture && d2 < 80*80)
                gray = (byte)((((int)(dx+80)/16 + (int)(dy+80)/16) & 1) == 0 ? 132 : 108);
            bool arrow = marker && Math.Abs(dy) <= 16 && Math.Abs(dx) <= (dy+16)*.5;
            int at = frame.At(x,y);
            frame.Pixels[at] = arrow ? (byte)30 : gray;
            frame.Pixels[at+1] = frame.Pixels[at+2] = arrow ? (byte)230 : gray;
            frame.Pixels[at+3] = 255;
        }
        return frame;
    }

    private static RgbaSquare Paint(bool marker = true, bool rim = true, bool flat = false, bool cyan = false)
    {
        var frame = new RgbaSquare(new byte[320 * 320 * 4], 320);
        for (int y = 0; y < 320; y++)
        for (int x = 0; x < 320; x++)
        {
            double dx = x + .5 - 128, dy = y + .5 - 109;
            double d2 = dx * dx + dy * dy;
            byte value = (byte)(rim && d2 >= 80 * 80 ? 12 : flat || dx < 0 ? 100 : 160);
            bool blue = cyan || (marker && d2 < 9 * 9);
            int at = frame.At(x, y);
            frame.Pixels[at] = blue ? (byte)30 : value;
            frame.Pixels[at + 1] = frame.Pixels[at + 2] = blue ? (byte)230 : value;
            frame.Pixels[at + 3] = 255;
        }
        return frame;
    }
}
