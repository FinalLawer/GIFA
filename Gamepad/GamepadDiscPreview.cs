using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Gifa.UI;

namespace Gifa.Gamepad;

internal sealed class GamepadDiscPreview : Canvas
{
    internal const double Extent = 232;

    internal GamepadDiscPreview()
    {
        Width = Height = Extent;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        AutomationProperties.SetName(this, "手柄圆盘八个方向示意图：按住左摇杆");
        var center = new Point(Extent / 2, Extent / 2);
        var outer = center.X * .9;
        var inner = outer * .34;
        AddCircle(center, outer, "DetailBrush");
        for (var sector = 0; sector < GamepadBindings.Directions.Length; sector++)
        {
            double angle = sector * Math.PI / 4;
            var wedge = new Path { Data = Wedge(center, angle, inner, outer - 2), Stretch = Stretch.None, StrokeThickness = 1 };
            wedge.SetResourceReference(Shape.FillProperty, "SectionBrush");
            wedge.SetResourceReference(Shape.StrokeProperty, "BorderBrush");
            Children.Add(wedge);
        }
        for (var sector = 0; sector < GamepadBindings.Directions.Length; sector++)
            AddLabel(GamepadBindings.Directions[sector].Title, PointAt(center, sector * Math.PI / 4, (inner + outer) / 2), 15);
        AddCircle(center, inner * .82, "CardBrush", stroke: 1.5);
        AddLabel("按住 L3", center, 12);
    }

    private void AddCircle(Point center, double radius, string fill, double stroke = 0)
    {
        var circle = new Ellipse { Width = radius * 2, Height = radius * 2, StrokeThickness = stroke };
        circle.SetResourceReference(Shape.FillProperty, fill);
        if (stroke > 0) circle.SetResourceReference(Shape.StrokeProperty, "BorderBrush");
        SetLeft(circle, center.X - radius);
        SetTop(circle, center.Y - radius);
        Children.Add(circle);
    }

    private void AddLabel(string value, Point center, double size)
    {
        var label = SettingsRows.Text(value, muted: true, size: size);
        label.Width = 68;
        label.Height = 20;
        label.TextAlignment = TextAlignment.Center;
        label.FontWeight = FontWeights.SemiBold;
        SetLeft(label, center.X - label.Width / 2);
        SetTop(label, center.Y - label.Height / 2);
        Children.Add(label);
    }

    private static StreamGeometry Wedge(Point center, double middle, double inner, double outer)
    {
        var start = middle - Math.PI / 8;
        var end = middle + Math.PI / 8;
        var wedge = new StreamGeometry();
        using (var lines = wedge.Open())
        {
            lines.BeginFigure(PointAt(center, start, outer), isFilled: true, isClosed: true);
            lines.ArcTo(PointAt(center, end, outer), new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, false);
            lines.LineTo(PointAt(center, end, inner), true, false);
            lines.ArcTo(PointAt(center, start, inner), new Size(inner, inner), 0, false, SweepDirection.Counterclockwise, true, false);
        }
        wedge.Freeze();
        return wedge;
    }

    private static Point PointAt(Point center, double angle, double radius) =>
        new(center.X + Math.Cos(angle) * radius, center.Y + Math.Sin(angle) * radius);
}
