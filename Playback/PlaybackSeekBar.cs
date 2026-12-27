using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Gifa.Playback;

internal sealed class PlaybackSeekBar : Slider
{
    private static readonly Brush TrackBrush = PlaybackChrome.ColorBrush(0xFFFFFF, 41);
    private static readonly Brush KnobShadow = PlaybackChrome.ColorBrush(0x000000, 64);
    private bool updating;
    private long ignoreSamplesUntil;
    private double requestedPosition;

    internal event Action<double>? SeekRequested;
    internal event Action<double, double>? PreviewChanged;
    internal event Action? SeekUnavailable;

    internal PlaybackSeekBar()
    {
        Template = new ControlTemplate(typeof(Slider));
        Minimum = Maximum = 0;
        SmallChange = 5;
        LargeChange = 30;
        Cursor = Cursors.Hand;
        IsDirectionReversed = false;
    }

    internal void Report(double position, double duration, bool seeked)
    {
        updating = true;
        try
        {
            Maximum = Math.Max(0, duration);
            if (!IsMouseCaptured && (seeked || Environment.TickCount64 >= ignoreSamplesUntil || Math.Abs(position - requestedPosition) < 1))
            {
                Value = Math.Clamp(position, 0, Maximum);
                ignoreSamplesUntil = 0;
            }
        }
        finally { updating = false; }
        InvalidateVisual();
    }

    internal void Reset()
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        ignoreSamplesUntil = 0;
        Report(0, 0, true);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var width = ActualWidth;
        var center = ActualHeight / 2;
        var emphasis = IsMouseOver || IsMouseCaptured || IsKeyboardFocused;
        var thickness = emphasis ? 5 : 3;
        var played = Maximum > 0 ? width * Value / Maximum : 0;
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        drawingContext.DrawRoundedRectangle(TrackBrush, null, new Rect(0, center - thickness / 2, width, thickness), 3, 3);
        if (played > 0)
            drawingContext.DrawRoundedRectangle(PlaybackChrome.Accent, null, new Rect(0, center - thickness / 2, played, thickness), 3, 3);
        if (emphasis)
        {
            drawingContext.DrawEllipse(KnobShadow, null, new Point(played, center + 1), 6, 6);
            drawingContext.DrawEllipse(Brushes.White, null, new Point(played, center), 5.5, 5.5);
        }
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        args.Handled = true;
        if (Maximum <= 0 || ActualWidth <= 0) { SeekUnavailable?.Invoke(); return; }
        CaptureMouse();
        ReadPointer(args);
        Request();
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        if (!IsMouseCaptured) return;
        args.Handled = true;
        ReadPointer(args);
        ReleaseMouseCapture();
        Request();
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        base.OnMouseMove(args);
        if (IsMouseCaptured) ReadPointer(args);
    }

    protected override void OnMouseEnter(MouseEventArgs args) { base.OnMouseEnter(args); InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs args) { base.OnMouseLeave(args); InvalidateVisual(); }
    protected override void OnLostMouseCapture(MouseEventArgs args) { base.OnLostMouseCapture(args); InvalidateVisual(); }

    protected override void OnValueChanged(double previous, double next)
    {
        base.OnValueChanged(previous, next);
        InvalidateVisual();
        if (!updating && Maximum > 0)
        {
            PreviewChanged?.Invoke(next, Maximum);
            Request();
        }
    }

    private void ReadPointer(MouseEventArgs args)
    {
        if (ActualWidth <= 0) return;
        updating = true;
        try { Value = Math.Clamp(args.GetPosition(this).X / ActualWidth, 0, 1) * Maximum; }
        finally { updating = false; }
        PreviewChanged?.Invoke(Value, Maximum);
        InvalidateVisual();
    }

    private void Request()
    {
        requestedPosition = Value;
        ignoreSamplesUntil = Environment.TickCount64 + 500;
        SeekRequested?.Invoke(Value);
    }
}
