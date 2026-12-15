using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Gifa.Bearing;

internal static class MarkerDesktop
{
    internal static Rect[] WorkAreas => Forms.Screen.AllScreens.Select(screen => ToRect(screen.WorkingArea)).ToArray();
    internal static Point Locate(MarkerPlacement placement)
    {
        var primary = ToRect(Forms.Screen.PrimaryScreen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1280, 720));
        var desired = new Point(placement.X ?? (int)primary.Left + 260, placement.Y ?? (int)primary.Top + 260);
        return Constrain(desired);
    }

    internal static Point Constrain(Point desired)
    {
        var nearest = desired;
        var distance = double.MaxValue;
        foreach (var area in WorkAreas)
        {
            var candidate = new Point(Math.Clamp(desired.X, area.Left, area.Right - 1),
                Math.Clamp(desired.Y, area.Top, area.Bottom - 1));
            var next = (desired - candidate).LengthSquared;
            if (next >= distance) continue;
            (distance, nearest) = (next, candidate);
        }
        return nearest;
    }

    private static Rect ToRect(System.Drawing.Rectangle rectangle) => new(rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height);
}

internal sealed class BearingMarker : Window
{
    private const int ExtendedStyle = -20;
    private const long Transparent = 0x20;
    private const long ToolWindow = 0x80;
    private const long NoActivate = 0x08000000;
    private const int HitTest = 0x0084;
    private const int MouseActivate = 0x0021;
    private const int DpiChangedMessage = 0x02E0;
    private readonly MarkerDrawing drawing;
    private readonly bool placing;
    private MarkerPlacement? applied;
    private Vector? dragOffset;
    private int wheelRemainder;
    private IntPtr handle;
    private bool safe;

    internal event Action<MarkerPlacement>? PlacementChanged;

    internal BearingMarker(bool placing = false)
    {
        this.placing = placing;
        drawing = new MarkerDrawing(placing);
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ResizeMode = ResizeMode.NoResize;
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = placing;
        IsHitTestVisible = placing;
        Topmost = true;
        Background = Brushes.Transparent;
        Width = Height = 246;
        Content = drawing;
        if (placing)
        {
            Title = "方位标记预览";
            drawing.Cursor = Cursors.SizeAll;
        }
        SourceInitialized += (_, _) => InitializeNative();
        Closed += (_, _) =>
        {
            handle = IntPtr.Zero;
            drawing.Draw(null, null, animate: false);
        };
    }

    internal void Draw(MarkerPlacement placement, BearingReading? arrow, BearingReading? view, bool animate = false, Vector? guideOffset = null)
    {
        if (handle == IntPtr.Zero) new WindowInteropHelper(this).EnsureHandle();
        if (!safe) throw new Win32Exception(placing ? "无法启用方位标记的拖动。" : "无法启用方位标记的鼠标穿透。");
        drawing.Draw(arrow, view, animate && !placing, guideOffset);
        var move = applied != placement;
        applied = placement;
        if (!IsVisible)
        {
            MoveTo(placement);
            Show();
            move = true;
        }
        if (move) MoveTo(placement);
    }

    internal void HideMarker()
    {
        drawing.Draw(null, null, animate: false);
        Hide();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonDown(args);
        if (!placing || applied is not { } placement) return;
        Activate();
        Focus();
        if (!CaptureMouse()) return;
        dragOffset = MarkerDesktop.Locate(placement) - CursorPixels();
        args.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        base.OnMouseMove(args);
        if (dragOffset is not { } offset || applied is not { } placement || args.LeftButton != MouseButtonState.Pressed) return;
        var center = MarkerDesktop.Constrain(CursorPixels() + offset);
        PlacementChanged?.Invoke(placement with { X = (int)center.X, Y = (int)center.Y });
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonUp(args);
        if (dragOffset is null) return;
        ReleaseMouseCapture();
        args.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs args)
    {
        dragOffset = null;
        base.OnLostMouseCapture(args);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs args)
    {
        base.OnMouseWheel(args);
        if (!placing || applied is not { } placement) return;
        wheelRemainder += args.Delta;
        var steps = wheelRemainder / 120;
        wheelRemainder %= 120;
        if (steps != 0)
        {
            var radius = Math.Clamp(placement.Radius + steps * 5, MarkerPlacement.MinRadius, MarkerPlacement.MaxRadius);
            PlacementChanged?.Invoke(placement with { Radius = radius });
        }
        args.Handled = true;
    }

    private static Point CursorPixels()
    {
        var cursor = Forms.Cursor.Position;
        return new Point(cursor.X, cursor.Y);
    }

    private void InitializeNative()
    {
        handle = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(handle);
        if (source is null) return;
        source.AddHook(Message);
        var style = GetWindowLongPtr(handle, ExtendedStyle).ToInt64();
        const long managed = Transparent | NoActivate | ToolWindow;
        var flags = placing ? ToolWindow : managed;
        SetWindowLongPtr(handle, ExtendedStyle, (IntPtr)((style & ~managed) | flags));
        safe = (GetWindowLongPtr(handle, ExtendedStyle).ToInt64() & managed) == flags;
    }

    private IntPtr Message(IntPtr window, int message, IntPtr value, IntPtr extra, ref bool handled)
    {
        if (!placing && message == HitTest) { handled = true; return (IntPtr)(-1); }
        if (!placing && message == MouseActivate) { handled = true; return (IntPtr)3; }
        if (message == DpiChangedMessage)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (IsVisible && applied is { } placement) MoveTo(placement);
            }));
        return IntPtr.Zero;
    }

    private void MoveTo(MarkerPlacement placement)
    {
        var center = MarkerDesktop.Locate(placement);
        var edge = (int)Math.Round(placement.Radius * 2.24);
        SetWindowPos(handle, (IntPtr)(-1), (int)Math.Round(center.X - edge / 2d), (int)Math.Round(center.Y - edge / 2d), edge, edge, placing ? 0x0214u : 0x0210u);
    }

    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
    [DllImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int left, int top, int width, int height, uint flags);

    private sealed class MarkerDrawing(bool preview) : FrameworkElement
    {
        private readonly BearingTween arrow = new(), view = new();
        private BearingArtwork? artwork;
        private bool rendering;
        private long lastRenderAt;

        private Vector? offset;
        internal void Draw(BearingReading? nextArrow, BearingReading? nextView, bool animate, Vector? guideOffset = null)
        {
            if (offset != guideOffset) { offset = guideOffset; InvalidateVisual(); }
            var before = (arrow.Shown?.Degrees, view.Shown);
            arrow.SetTarget(nextArrow, animate);
            view.SetTarget(nextView, animate);
            if (before != (arrow.Shown?.Degrees, view.Shown)) InvalidateVisual();
            UpdateRendering();
        }

        private void UpdateRendering()
        {
            var moving = arrow.Moving || view.Moving;
            if (moving == rendering) return;
            rendering = moving;
            if (moving)
            {
                lastRenderAt = Stopwatch.GetTimestamp();
                CompositionTarget.Rendering += RenderTween;
            }
            else CompositionTarget.Rendering -= RenderTween;
        }

        private void RenderTween(object? sender, EventArgs e)
        {
            var now = Stopwatch.GetTimestamp();
            // Chase 45% of the remaining angle at 60 Hz, independently of refresh rate and sampling cadence.
            var fraction = 1 - Math.Pow(.55, Stopwatch.GetElapsedTime(lastRenderAt, now).TotalSeconds * 60);
            lastRenderAt = now;
            arrow.Advance(fraction);
            view.Advance(fraction);
            InvalidateVisual();
            UpdateRendering();
        }

        protected override void OnRender(DrawingContext context)
        {
            var radius = Math.Min(ActualWidth, ActualHeight) * .43;
            if (radius <= 0) return;
            if (artwork is null || artwork.Radius != radius) artwork = new BearingArtwork(radius);
            var sample = preview ? new BearingReading(90, 1) : (BearingReading?)null;
            artwork.Render(context, new Point(ActualWidth / 2, ActualHeight / 2), arrow.Shown ?? sample, view.Shown ?? sample, preview);
            if (offset is not Vector shift) return;
            var center = new Point(ActualWidth/2,ActualHeight/2);
            var gold = new Pen(Brushes.Gold,2);
            var border = new Pen(Brushes.Black,4);
            if (shift.Length <= 4)
            {
                double r=Math.Max(10,radius*.18);
                context.DrawEllipse(null,border,center,r,r);
                context.DrawEllipse(null,gold,center,r,r);
                return;
            }
            var at = center + shift * (Math.Min(ActualWidth,ActualHeight)/(2.24*80));
            var size = Math.Clamp(radius*.087,6.5,12);
            context.PushTransform(new RotateTransform(45,at.X,at.Y));
            context.DrawRectangle(Brushes.Gold,new Pen(Brushes.Black,1.75),new Rect(at.X-size*.75,at.Y-size*.75,size*1.5,size*1.5));
            context.Pop();
        }
    }
}
