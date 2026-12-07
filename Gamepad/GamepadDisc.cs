using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Gifa.Input;

namespace Gifa.Gamepad;

internal sealed class GamepadDisc : Window
{
    private const int Diameter = 296;
    private const int ExtendedStyle = -20;
    private const long Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
    private const uint PlaceFlags = 0x0010 | 0x0200;
    private readonly DiscDrawing drawing = new();
    private nint placementAnchor;
    private Placement? placement;

    internal GamepadDisc()
    {
        Title = "手柄快捷圆盘";
        Width = Height = Diameter;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;
        Content = drawing;
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var style = GetWindowLongPtr(handle, ExtendedStyle).ToInt64() | Transparent | ToolWindow | NoActivate;
            SetWindowLongPtr(handle, ExtendedStyle, new IntPtr(style));
            HwndSource.FromHwnd(handle)?.AddHook(WindowMessage);
        };
    }

    internal bool Present(nint anchor, GamepadBindings bindings, int? highlight)
    {
        drawing.Update(bindings, highlight);
        if (IsVisible) return placementAnchor == anchor || Reposition(anchor);
        if (!Reposition(anchor)) return false;
        Show();
        placement = null;
        return Reposition(anchor);
    }

    internal bool Reposition(nint anchor)
    {
        if (anchor == 0 || !GetWindowRect(anchor, out var player)) return false;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(anchor, 2), ref monitor)) return false;
        var work = monitor.Work;
        var dpi = GetDpiForWindow(anchor);
        var size = Math.Min((int)Math.Round(Diameter * (dpi == 0 ? 96 : dpi) / 96d),
            Math.Min(work.Right - work.Left, work.Bottom - work.Top));
        if (size <= 0) return false;
        var target = new Placement(
            Math.Clamp(player.Left + (player.Right - player.Left - size) / 2, work.Left, work.Right - size),
            Math.Clamp(player.Top + (player.Bottom - player.Top - size) / 2, work.Top, work.Bottom - size), size);
        if (placement == target && placementAnchor == anchor) return true;
        var handle = new WindowInteropHelper(this).EnsureHandle();
        if (!SetWindowPos(handle, new IntPtr(-1), target.Left, target.Top, target.Size, target.Size, PlaceFlags)) return false;
        placement = target;
        placementAnchor = anchor;
        return true;
    }

    internal void Dismiss()
    {
        if (IsVisible) Hide();
        placement = null;
        placementAnchor = 0;
    }

    private static nint WindowMessage(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case 0x0084: handled = true; return -1;
            case 0x0021: handled = true; return 3;
            default: return 0;
        }
    }

    private readonly record struct Placement(int Left, int Top, int Size);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SetWindowPos(nint window, nint after, int left, int top, int width, int height, uint flags);

    private sealed class DiscDrawing : FrameworkElement
    {
        private static readonly SolidColorBrush Glass = ColorBrush(222, 14, 18, 15);
        private static readonly SolidColorBrush Center = ColorBrush(228, 8, 11, 9);
        private static readonly SolidColorBrush Idle = ColorBrush(16, 255, 255, 255);
        private static readonly SolidColorBrush Gold = ColorBrush(125, 240, 180, 41);
        private static readonly SolidColorBrush Bright = ColorBrush(255, 255, 248, 230);
        private static readonly SolidColorBrush Dim = ColorBrush(180, 238, 242, 236);
        private static readonly Pen Outline = Stroke(ColorBrush(64, 255, 255, 255), 1);
        private static readonly Pen Selected = Stroke(ColorBrush(240, 240, 180, 41), 2);
        private static readonly Typeface Font = new(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        private static readonly CultureInfo LanguageCulture = CultureInfo.GetCultureInfo("zh-CN");
        private GamepadBindings bindings = GamepadBindings.Defaults();
        private int? highlight;

        internal void Update(GamepadBindings next, int? sector)
        {
            if (ReferenceEquals(bindings, next) && highlight == sector) return;
            bindings = next;
            highlight = sector;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext context)
        {
            base.OnRender(context);
            var center = new Point(RenderSize.Width / 2, RenderSize.Height / 2);
            var outside = Math.Min(center.X, center.Y) * .9;
            if (outside <= 4) return;
            var inside = outside * .34;
            var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            context.DrawEllipse(Glass, null, center, outside, outside);
            for (var sector = 0; sector < 8; sector++)
            {
                var middle = Math.PI * sector / 4;
                var active = highlight == sector;
                context.DrawGeometry(active ? Gold : Idle, active ? Selected : Outline,
                    Wedge(center, middle, inside, outside - (active ? 0 : 2)));
                var label = GamepadBindings.Choices[GamepadBindings.ChoiceIndex(bindings[sector])].ShortTitle;
                Text(context, label, PointAt(center, middle, (inside + outside) / 2), Math.Clamp(outside * .11, 9, 15),
                    active ? Bright : Dim, pixelsPerDip);
            }
            context.DrawEllipse(Center, highlight is not null ? Selected : Outline, center, inside * .84, inside * .84);
            var hint = highlight is { } chosen ? bindings[chosen] == PlayerAction.HoldRate ? "回中恢复" : "回中触发" : "推杆选择";
            Text(context, hint, center, Math.Clamp(outside * .09, 8, 12), highlight is not null ? Bright : Dim, pixelsPerDip);
        }

        private static void Text(DrawingContext context, string label, Point center, double size, Brush brush, double pixelsPerDip)
        {
            var text = new FormattedText(label, LanguageCulture, FlowDirection.LeftToRight, Font, size, brush, pixelsPerDip);
            context.DrawText(text, new(center.X - text.Width / 2, center.Y - text.Height / 2));
        }

        private static Geometry Wedge(Point center, double middle, double inside, double outside)
        {
            var start = middle - Math.PI / 8;
            var end = middle + Math.PI / 8;
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                path.BeginFigure(PointAt(center, start, outside), isFilled: true, isClosed: true);
                path.ArcTo(PointAt(center, end, outside), new(outside, outside), 0, false, SweepDirection.Clockwise, true, false);
                path.LineTo(PointAt(center, end, inside), true, false);
                path.ArcTo(PointAt(center, start, inside), new(inside, inside), 0, false, SweepDirection.Counterclockwise, true, false);
            }
            geometry.Freeze();
            return geometry;
        }

        private static Point PointAt(Point center, double angle, double radius) =>
            new(center.X + Math.Cos(angle) * radius, center.Y + Math.Sin(angle) * radius);

        private static SolidColorBrush ColorBrush(byte alpha, byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
            brush.Freeze();
            return brush;
        }

        private static Pen Stroke(Brush brush, double width)
        {
            var pen = new Pen(brush, width);
            pen.Freeze();
            return pen;
        }
    }
}
