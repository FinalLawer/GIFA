using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Gifa.Story;
using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using ScreenRectangle = System.Drawing.Rectangle;

namespace Gifa.Routes;

internal static class GuidePositionOverlay
{
    private const double Radius = MiniMapMatching.Edge * .45;
    private static readonly Brush Gold = Freeze(new SolidColorBrush(Color.FromRgb(255, 217, 106)));
    private static readonly Brush Dark = Freeze(new SolidColorBrush(Color.FromArgb(230, 40, 28, 11)));
    private static readonly Pen PositionOutline = Freeze(new Pen(Dark, 1.8));
    private static readonly EllipseGeometry MapClip = Freeze(new EllipseGeometry(MiniMapMatching.Center, Radius + 1, Radius + 1));

    internal static ScreenRectangle MiniMapArea(StoryTarget target)
    {
        var scale = target.Client.Height / 1080d;
        return new(target.Client.Left + (int)Math.Round(62 * scale), target.Client.Top + (int)Math.Round(19 * scale),
            (int)Math.Round(MiniMapMatching.Edge * scale), (int)Math.Round(MiniMapMatching.Edge * scale));
    }

    internal static MapFeatures? Capture(StoryTarget target, ScreenRectangle area)
    {
        if (!StoryWindow.HasClearView(target, area)) return null;
        using var raw = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(raw))
            graphics.CopyFromScreen(area.Location, System.Drawing.Point.Empty, area.Size);
        using var resized = new Bitmap(raw, MiniMapMatching.Edge, MiniMapMatching.Edge);
        var canvas = new ScreenRectangle(0, 0, resized.Width, resized.Height);
        var contents = resized.LockBits(canvas, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var gray = new byte[canvas.Width * canvas.Height];
            var row = new byte[canvas.Width * 4];
            for (var y = 0; y < canvas.Height; y++)
            {
                Marshal.Copy(contents.Scan0 + y * contents.Stride, row, 0, row.Length);
                for (var x = 0; x < canvas.Width; x++)
                    gray[y * canvas.Width + x] = (byte)((29 * row[4 * x] + 150 * row[4 * x + 1] + 77 * row[4 * x + 2]) >> 8);
            }
            return MiniMapMatching.MiniMap(gray);
        }
        finally { resized.UnlockBits(contents); }
    }

    internal static bool IsVisible(Point position) => (position - MiniMapMatching.Center).LengthSquared <= Radius * Radius;

    internal static void Draw(DrawingVisual visual, Point position, double width)
    {
        using var context = visual.RenderOpen();
        var scale = width / MiniMapMatching.Edge;
        context.PushTransform(new ScaleTransform(scale, scale));
        context.PushClip(MapClip);
        context.DrawEllipse(Gold, PositionOutline, position, 4, 4);
        context.Pop();
        context.Pop();
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
