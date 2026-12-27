using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Gifa.UI;

public sealed class LineIcon : FrameworkElement
{
    private static readonly IReadOnlyDictionary<string, Geometry> Shapes = new Dictionary<string, Geometry>(StringComparer.Ordinal)
    {
        ["guides"] = Lines("M3 8L12 3 21 8 12 13Z M3 12L12 17 21 12 M3 16L12 21 21 16"),
        ["bearing"] = Combine(Circle(12, 12, 9), Lines("M15.6 8.4L13.5 13.5 8.4 15.6 10.5 10.5Z")),
        ["target"] = Combine(Circle(12, 12, 7.5), Lines("M12 2.5V6.5 M12 17.5V21.5 M2.5 12H6.5 M17.5 12H21.5")),
        ["update"] = Lines("M20 10A8 8 0 0 0 5.5 7 M4 14A8 8 0 0 0 18.5 17 M20 5V10H15 M4 19V14H9"),
        ["player"] = Combine(new RectangleGeometry(new Rect(3, 4.5, 18, 15), 2, 2), Lines("M3 9.5H21 M7 7H7.1 M9.5 7H9.6")),
        ["shortcuts"] = Combine(new RectangleGeometry(new Rect(2.5, 6, 19, 12), 2, 2), Lines("M6 10H6.1 M10 10H10.1 M14 10H14.1 M18 10H18.1 M6 14H6.1 M10 14H10.1 M14 14H14.1 M18 14H18.1")),
        ["assistance"] = Lines("M7.5 6H16.5C18.5 6 19.8 7.2 20.3 9.2L22 16C22.5 18.3 20.3 19.4 18.7 18.1L15.5 15.5H8.5L5.3 18.1C3.7 19.4 1.5 18.3 2 16L3.7 9.2C4.2 7.2 5.5 6 7.5 6Z M6 10.5H10 M8 8.5V12.5 M15.5 11.5H15.6 M18 9H18.1"),
        ["settings"] = Combine(Circle(12, 12, 3), Lines("M9.8 3H14.2L14.8 5.6 16.4 6.5 19 5.7 21.2 9.5 19.2 11.3 19.2 12.7 21.2 14.5 19 18.3 16.4 17.5 14.8 18.4 14.2 21H9.8L9.2 18.4 7.6 17.5 5 18.3 2.8 14.5 4.8 12.7 4.8 11.3 2.8 9.5 5 5.7 7.6 6.5 9.2 5.6Z")),
        ["sidebar"] = Combine(new RectangleGeometry(new Rect(3, 5, 18, 14), 2, 2), Lines("M9 5V19")),
        ["account"] = Combine(Circle(12, 8, 3.5), Lines("M5 20V18A3 3 0 0 1 8 15H16A3 3 0 0 1 19 18V20Z")),
        ["stop"] = new RectangleGeometry(new Rect(6, 6, 12, 12), 1, 1),
        ["plus"] = Lines("M12 5V19 M5 12H19"),
        ["search"] = Combine(Circle(10.5, 10.5, 5.5), Lines("M15 15L20 20")),
        ["resume"] = Lines("M4 5V19L14 12Z M17 5V19"),
        ["play"] = Lines("M8 5.5V18.5L18.5 12Z"),
        ["check"] = Lines("M5 12L9 16 19 6"),
        ["video"] = Combine(new RectangleGeometry(new Rect(3, 5, 13, 14), 2, 2), Lines("M16 10L21 7V17L16 14Z")),
        ["sliders"] = Combine(Circle(15, 7, 2), Circle(9, 17, 2), Lines("M4 7H13 M17 7H20 M4 17H7 M11 17H20")),
        ["warn"] = Lines("M12 4L21 20H3Z M12 10V14 M12 17H12.1"),
        ["clock"] = Combine(Circle(12, 12, 9), Lines("M12 7V12L15.5 14")),
        ["pin"] = Lines("M9 3H15L14 9 17 12V14H7V12L10 9Z M12 14V21"),
        ["eye"] = Combine(Circle(12, 12, 2.5), Lines("M2.5 12Q12 1 21.5 12Q12 23 2.5 12Z")),
        ["cursor"] = Lines("M5 3L19 11 12.5 12.5 9.5 19Z"),
        ["volume"] = Lines("M4 9V15H8L13 19V5L8 9Z M17 9A4 4 0 0 1 17 15 M19.5 6.5A7.5 7.5 0 0 1 19.5 17.5"),
        ["link"] = Lines("M10.5 13.5A3.8 3.8 0 0 0 15.9 13.5L19.6 9.8A3.8 3.8 0 0 0 14.2 4.4L12.2 6.4 M13.5 10.5A3.8 3.8 0 0 0 8.1 10.5L4.4 14.2A3.8 3.8 0 0 0 9.8 19.6L11.8 17.6"),
        ["sun"] = Combine(Circle(12, 12, 4), Lines("M12 2V4 M12 20V22 M2 12H4 M20 12H22 M4.9 4.9L6.3 6.3 M17.7 17.7L19.1 19.1 M19.1 4.9L17.7 6.3 M6.3 17.7L4.9 19.1")),
        ["moon"] = Lines("M20.7 14.3A8.8 8.8 0 0 1 9.7 3.3A9 9 0 1 0 20.7 14.3Z"),
        ["minimize"] = Lines("M4 12H20"),
        ["maximize"] = Lines("M4 4H20V20H4Z"),
        ["restore"] = Lines("M8 4H20V16H17 M4 8H16V20H4Z"),
        ["close"] = Lines("M4 4L20 20 M20 4L4 20")
    };

    public static readonly DependencyProperty SymbolProperty = DependencyProperty.Register(nameof(Symbol), typeof(string), typeof(LineIcon),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(LineIcon),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));
    public string Symbol { get => (string)GetValue(SymbolProperty); set => SetValue(SymbolProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override void OnRender(DrawingContext context)
    {
        if (!Shapes.TryGetValue(Symbol ?? string.Empty, out var shape) || ActualWidth <= 0 || ActualHeight <= 0) return;
        var edge = Math.Min(ActualWidth, ActualHeight);
        var pen = new Pen(Foreground, 1.65) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        context.PushTransform(new TranslateTransform((ActualWidth - edge) / 2, (ActualHeight - edge) / 2));
        context.PushTransform(new ScaleTransform(edge / 24, edge / 24));
        context.DrawGeometry(null, pen, shape);
        context.Pop();
        context.Pop();
    }

    private static Geometry Lines(string path) { var value = Geometry.Parse(path); value.Freeze(); return value; }
    private static Geometry Circle(double x, double y, double radius) => new EllipseGeometry(new Point(x, y), radius, radius);
    private static Geometry Combine(params Geometry[] values)
    {
        var result = new GeometryGroup();
        foreach (var value in values) result.Children.Add(value);
        result.Freeze();
        return result;
    }
}
