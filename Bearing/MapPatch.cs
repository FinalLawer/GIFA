// SPDX-License-Identifier: GPL-3.0-only
// Keep the projection and mask compatible with GIFA MapPair's 160 x 160 patches.
using System.Drawing;

namespace Gifa.Bearing;

internal static class MapPatch
{
    private const int Size = 160;
    private const int Radius = Size / 2;

    // The game image is the verified top-left client square. A saved placement
    // does not prove the HUD is visible, or that it is still at that position.
    internal static byte[]? Game(RgbaSquare frame, Rectangle area, MarkerPlacement placement) =>
        Game(frame, area, placement, out _);

    internal static byte[]? Game(RgbaSquare frame, Rectangle area, MarkerPlacement placement, out string issue)
    {
        var patch = Game(frame, area, placement, out issue, out _, out bool weakRim);
        if (!weakRim) return patch;
        issue = "未识别到游戏小地图边缘，请回到探索画面";
        return null;
    }

    // Weak candidates must independently match guide terrain before use.
    internal static byte[]? Game(RgbaSquare frame, Rectangle area, MarkerPlacement placement,
        out string issue, out double rimScore, out bool weakRim)
    {
        rimScore = 0;
        weakRim = false;
        issue = "游戏窗口或标记位置已变化，请重新对齐";
        if (!ValidFrame(frame) || frame.Edge != area.Width || !Fits(area, placement)) return null;
        double x = placement.X!.Value - area.Left, y = placement.Y!.Value - area.Top;
        var expected = new MapCircle(x / area.Width, y / area.Height, (double)placement.Radius / area.Width, 1);
        if (!HasMarker(frame,x,y,placement.Radius))
        {
            issue = "标记中心没有青色箭头，请露出游戏小地图或重新对齐";
            return null;
        }
        // The calibration already fixes the search centre. Check that exact rim first.
        // This works even when the avatar touches a cyan terrain feature.
        rimScore = MapLocator.CalibratedRimScore(frame, expected, out bool distinctWeakRim);
        if (rimScore < .43)
        {
            var found = MapLocator.Locate(frame);
            if (found is not { } circle || (circle.Score < .43 && !distinctWeakRim))
            {
                issue = "未识别到游戏小地图边缘，请回到探索画面";
                return null;
            }
            if (!MapLocator.Near(circle, expected)) return null;
            rimScore = Math.Max(rimScore, circle.Score);
        }
        var result = Project(frame, x, y, placement.Radius);
        weakRim = result != null && rimScore < .43;
        issue = result == null ? "游戏地图缺少地形细节" : "";
        return result;
    }

    internal static bool Fits(Rectangle area, MarkerPlacement placement)
    {
        if (area.Width != area.Height || area.Width is < 96 or > 4096 || !placement.Valid ||
            placement.X is not int x || placement.Y is not int y) return false;
        int r = placement.Radius;
        return area.Contains(new Rectangle(x - r, y - r, 2 * r, 2 * r));
    }

    // The video caller supplies a calibrated inscribed circle. Its rim can be
    // clipped by the guide layout, so check the inner disc and central marker.
    public static byte[]? Normalize(RgbaSquare map) =>
        ValidFrame(map) ? Project(map, map.Edge * .5, map.Edge * .5, map.Edge * .5) : null;

    private static bool ValidFrame(RgbaSquare frame) =>
        frame.Edge is >= 40 and <= 4096 && frame.Pixels is { } pixels &&
        frame.Offset >= 0 && frame.Stride >= 4 * frame.Edge &&
        frame.Offset + (long)(frame.Edge - 1) * frame.Stride + 4 * frame.Edge <= pixels.Length;

    private static byte[]? Project(RgbaSquare frame, double cx, double cy, double radius)
    {
        if (!HasMarker(frame, cx, cy, radius)) return null;

        // Pixel centres. Keep zero exclusively for masked terrain, including
        // the avatar, rim, and guide compass lettering at the cardinal points.
        var result = new byte[Size * Size];
        long sum = 0, squares = 0;
        int count = 0;
        for (int y = 0; y < Size; y++)
        for (int x = 0; x < Size; x++)
        {
            double u = (x + .5 - Radius) / Radius, v = (y + .5 - Radius) / Radius;
            double d2 = u*u + v*v;
            if (d2 < .19*.19 || d2 > .78*.78 ||
                (Math.Min(Math.Abs(u), Math.Abs(v)) < .22 &&
                 Math.Max(Math.Abs(u), Math.Abs(v)) > .60)) continue;
            int value = Gray(frame, cx + u*radius - .5, cy + v*radius - .5);
            result[y*Size+x] = (byte)value;
            sum += value;
            squares += value*value;
            count++;
        }
        // A flat disc with a centre icon has no usable terrain.
        return squares*count - sum*sum >= 16L*count*count ? result : null;
    }

    private static bool HasMarker(RgbaSquare frame, double cx, double cy, double radius)
    {
        // A cyan scene can satisfy the author layout's minimum pixel count.
        // Check that cyan is concentrated near the player, not spread evenly.
        int core = 0, surround = 0;
        for (int y = -12; y <= 12; y++)
        for (int x = -12; x <= 12; x++)
        {
            int d2 = x*x + y*y;
            if (d2 > 144) continue;
            int pos = frame.At((int)(cx + x*radius/40), (int)(cy + y*radius/40));
            var bytes = frame.Pixels;
            int r = bytes[pos], g = bytes[pos+1], b = bytes[pos+2];
            if (g < 130 || b < 150 || Math.Min(g,b)-r < 65 || b < g-30) continue;
            if (d2 <= 25) core++;
            else if (d2 >= 64) surround++;
        }
        return core >= 8 && 2*core > surround;
    }

    private static int Gray(RgbaSquare frame, double x, double y)
    {
        int ix = (int)x, iy = (int)y;
        double dx = x-ix, dy = y-iy;
        int top = frame.At(ix, iy), bottom = frame.At(ix, iy+1);
        var rgb = frame.Pixels;
        int Luma(int i) => 77*rgb[i] + 150*rgb[i+1] + 29*rgb[i+2];
        double a = Luma(top)*(1-dx) + Luma(top+4)*dx;
        double b = Luma(bottom)*(1-dx) + Luma(bottom+4)*dx;
        return Math.Max(1, (int)Math.Round((a*(1-dy) + b*dy)/256));
    }
}
