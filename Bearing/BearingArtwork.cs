using System.Windows;
using System.Windows.Media;

namespace Gifa.Bearing;

internal sealed class BearingArtwork
{
    private static readonly SolidColorBrush Guide = BrushOf(184, 255, 47, 47);
    private static readonly SolidColorBrush PlacementFill = BrushOf(36, 18, 18, 17);
    private static readonly SolidColorBrush ArrowEdge = BrushOf(245, 255, 255, 255);
    private static readonly SolidColorBrush ArrowHighlight = BrushOf(43, 255, 255, 255);
    private static readonly SolidColorBrush ArcEdge = BrushOf(204, 4, 36, 17);
    private static readonly Pen Crosshair = Freeze(new Pen(Guide, 1.5));
    private static readonly Pen Ring = Freeze(new Pen(Guide, 1.5) { DashStyle = new DashStyle([6 / 1.5, 7 / 1.5], 0), DashCap = PenLineCap.Flat });
    private static readonly (double Spread, byte Alpha)[] ShadowLayers = [(1, 4), (.76, 8), (.52, 13), (.3, 20), (.14, 30), (.03, 42)];
    private readonly (DrawingGroup Shadow, DrawingGroup Body) arrow;
    private readonly (DrawingGroup Shadow, DrawingGroup Body) arc;

    internal double Radius { get; }

    internal BearingArtwork(double radius)
    {
        Radius = radius;
        arrow = BuildArrow(radius);
        arc = BuildArc(radius);
    }

    internal void Render(DrawingContext context, Point center, BearingReading? heading, BearingReading? view, bool placing)
    {
        context.PushTransform(new TranslateTransform(center.X, center.Y));
        if (placing)
        {
            context.DrawEllipse(PlacementFill, Ring, new Point(), Radius, Radius);
            context.DrawLine(Crosshair, new Point(-9, 0), new Point(9, 0));
            context.DrawLine(Crosshair, new Point(0, -9), new Point(0, 9));
        }
        if (view is { } camera)
        {
            context.PushOpacity(.5 + .5 * Math.Clamp(camera.Confidence, 0, 1));
            DrawIndicator(context, arc, camera.Degrees, 0);
            context.Pop();
        }
        if (heading is { } facing) DrawIndicator(context, arrow, facing.Degrees, 1);
        context.Pop();
    }

    private static void DrawIndicator(DrawingContext context, (DrawingGroup Shadow, DrawingGroup Body) art, double degrees, double shadowDrop)
    {
        var rotation = new RotateTransform(BearingAngles.Compass(degrees) - 90);
        context.PushTransform(new TranslateTransform(0, shadowDrop));
        context.PushTransform(rotation);
        context.DrawDrawing(art.Shadow);
        context.Pop();
        context.Pop();
        context.PushTransform(rotation);
        context.DrawDrawing(art.Body);
        context.Pop();
    }

    private static (DrawingGroup Shadow, DrawingGroup Body) BuildArrow(double radius)
    {
        var tip = radius * .9;
        var tail = radius * .4;
        var headLength = Math.Max(13, radius * .24);
        var headWidth = headLength * .56;
        var barb = tip - headLength;
        var neck = tip - headLength * .74;
        var neckWidth = Math.Max(2.6, headLength * .2);
        var tailWidth = neckWidth * .45;
        var outline = Math.Clamp(radius * .02, 1.5, 3.5);
        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            path.BeginFigure(new Point(tail, -tailWidth), true, true);
            path.PolyLineTo([
                new(neck, -neckWidth), new(barb, -headWidth), new(tip, 0),
                new(barb, headWidth), new(neck, neckWidth), new(tail, tailWidth)
            ], true, false);
        }
        shape.Freeze();
        var fill = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(tail, 0), EndPoint = new Point(tip, 0),
            ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation,
            GradientStops = [new(Color.FromRgb(196, 18, 29), 0), new(Color.FromRgb(255, 47, 47), .55), new(Color.FromRgb(255, 90, 72), 1)]
        };
        var body = new DrawingGroup();
        using (var context = body.Open())
        {
            context.DrawGeometry(null, Stroke(ArrowEdge, outline * 2), shape);
            context.DrawGeometry(fill, null, shape);
            context.PushClip(shape);
            context.DrawRectangle(ArrowHighlight, null, new Rect(tail - outline, -headWidth - outline, tip - tail + outline * 2, headWidth + outline));
            context.Pop();
        }
        return (Shadow(shape, outline, Math.Clamp(radius * .06, 3, 12)), Freeze(body));
    }

    private static (DrawingGroup Shadow, DrawingGroup Body) BuildArc(double radius)
    {
        const double coneWidth = 90;
        var halfDegrees = Math.Clamp(coneWidth * .45, 18, 34);
        var half = halfDegrees * Math.PI / 180;
        var width = Math.Max(4.5, radius * .085);
        var edge = Math.Clamp(radius * .013, 1.25, 2.5);
        var tickHeight = Math.Max(0, Math.Min(width * .85, radius * .15 - width / 2 - edge));
        var tickHalf = width * 1.5 / radius;
        var samples = (int)Math.Ceiling(halfDegrees);
        var offsets = new List<double>(samples + 18);
        for (var index = 0; index <= samples; index++) offsets.Add(-half + 2 * half * index / samples);
        for (var index = -8; index <= 8; index++) offsets.Add(tickHalf * index / 8);
        offsets.Sort();

        double Thick(double offset)
        {
            var end = Math.Clamp((Math.Abs(offset) / half - .4) / .6, 0, 1);
            return width * (1 - .55 * end * end * (3 - 2 * end));
        }
        Point Outer(double offset)
        {
            var tip = Math.Max(0, 1 - Math.Abs(offset) / tickHalf);
            return Polar(offset, radius + Thick(offset) / 2 + tickHeight * tip * tip);
        }
        Point Inner(double offset) => Polar(offset, radius - Thick(offset) / 2);
        var cap = Thick(half) / 2;
        var capSize = new Size(cap, cap);
        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            path.BeginFigure(Outer(offsets[0]), true, true);
            for (var index = 1; index < offsets.Count; index++) path.LineTo(Outer(offsets[index]), true, false);
            path.ArcTo(Inner(half), capSize, 0, false, SweepDirection.Clockwise, true, false);
            for (var index = offsets.Count - 2; index >= 0; index--) path.LineTo(Inner(offsets[index]), true, false);
            path.ArcTo(Outer(-half), capSize, 0, false, SweepDirection.Clockwise, true, false);
        }
        shape.Freeze();
        var inner = radius - width / 2;
        var outer = radius + width / 2 + tickHeight;
        var fill = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute, Center = new Point(), GradientOrigin = new Point(), RadiusX = outer, RadiusY = outer,
            ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation,
            GradientStops = [
                new(Color.FromRgb(147, 247, 180), inner / outer),
                new(Color.FromRgb(53, 217, 107), (inner + (outer - inner) * .45) / outer),
                new(Color.FromRgb(31, 174, 82), 1)
            ]
        };
        var body = new DrawingGroup();
        using (var context = body.Open())
        {
            context.DrawGeometry(null, Stroke(ArcEdge, edge * 2), shape);
            context.DrawGeometry(fill, null, shape);
        }
        return (Shadow(shape, edge, Math.Clamp(radius * .05, 3, 10)), Freeze(body));
    }

    private static DrawingGroup Shadow(Geometry shape, double outline, double blur)
    {
        var group = new DrawingGroup();
        using (var context = group.Open())
            foreach (var (width, alpha) in ShadowLayers)
                context.DrawGeometry(null, Stroke(BrushOf(alpha, 0, 0, 0), 2 * (outline + blur * width)), shape);
        return Freeze(group);
    }

    private static Point Polar(double angle, double radius) => new(Math.Cos(angle) * radius, Math.Sin(angle) * radius);
    private static Pen Stroke(Brush brush, double width) => new(brush, width) { LineJoin = PenLineJoin.Round };
    private static SolidColorBrush BrushOf(byte alpha, byte red, byte green, byte blue) => Freeze(new SolidColorBrush(Color.FromArgb(alpha, red, green, blue)));

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
