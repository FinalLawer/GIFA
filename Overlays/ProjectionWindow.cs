using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Gifa.Core;

namespace Gifa.Overlays;

internal readonly record struct ProjectionArea(int Left, int Top, int Width, int Height, double PixelsPerDip)
{
    internal double LogicalWidth => Width / PixelsPerDip;
    internal double LogicalHeight => Height / PixelsPerDip;

    internal ProjectionArea TopStrip(double coverage) => this with
    {
        Height = Math.Max(1, (int)Math.Round(Height * AppSettings.NormalizeDanmakuCoverage(coverage), MidpointRounding.AwayFromZero))
    };

    internal ProjectionArea BottomStrip()
    {
        var height = Math.Min(Height, (int)Math.Ceiling(Math.Max(120 * PixelsPerDip, .25 * Height)));
        return this with { Top = Top + Height - height, Height = height };
    }
}

internal sealed class ProjectionWindow : IDisposable
{
    internal const int Popup = unchecked((int)0x80000000);
    private const int Topmost = 0x00000008;
    private const int Transparent = 0x00000020;
    private const int ToolWindow = 0x00000080;
    private const int NoActivate = 0x08000000;
    internal const int OverlayStyles = Topmost | Transparent | ToolWindow | NoActivate;
    private const uint ShowWithoutActivation = 0x0001 | 0x0002 | 0x0010 | 0x0040;
    private readonly HwndSource source;
    private ProjectionArea area;
    private DrawingVisual? scrolling;
    private int sceneVersion = -1;
    private double scrollOrigin;
    private bool shown;

    internal DrawingVisual Visual { get; } = new();

    internal ProjectionWindow(ProjectionArea area, string title)
    {
        this.area = area;
        var parameters = new HwndSourceParameters(title, area.Width, area.Height)
        {
            PositionX = area.Left,
            PositionY = area.Top,
            WindowStyle = Popup,
            ExtendedWindowStyle = OverlayStyles,
            UsesPerPixelOpacity = true,
            HwndSourceHook = ProcessMessage
        };
        source = new HwndSource(parameters);
        try
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
            source.RootVisual = Visual;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    internal void SetArea(ProjectionArea next)
    {
        if (area == next) return;
        SetBounds(source.Handle, next);
        area = next;
    }

    // The fallback updates one retained group transform per WPF frame, not the sprite drawing commands.
    internal void RenderDanmaku(DanmakuTrack track, double time, double opacity)
    {
        if (scrolling is null)
        {
            scrolling = new DrawingVisual();
            Visual.Children.Add(scrolling);
        }
        if (sceneVersion != track.SceneVersion)
        {
            scrollOrigin = time;
            using var context = scrolling.RenderOpen();
            foreach (var comment in track.Visible)
                context.DrawImage(comment.Sprite.Image,
                    new Rect(comment.LeftAt(track, time), comment.Top, comment.Sprite.Width, comment.Sprite.Height));
            sceneVersion = track.SceneVersion;
        }
        scrolling.Offset = new Vector((scrollOrigin - time) * track.Speed, 0);
        Visual.Opacity = opacity;
        Show();
    }

    internal void Show()
    {
        if (shown) return;
        ShowInactive(source.Handle);
        shown = true;
    }

    internal void Hide()
    {
        if (!shown) return;
        HideWindow(source.Handle);
        (scrolling ?? Visual).RenderOpen().Close();
        sceneVersion = -1;
        shown = false;
    }

    internal static void SetBounds(IntPtr handle, ProjectionArea area)
    {
        const uint noZOrder = 0x0004, noActivate = 0x0010;
        if (!SetWindowPos(handle, IntPtr.Zero, area.Left, area.Top, area.Width, area.Height, noZOrder | noActivate))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal static void ShowInactive(IntPtr handle)
    {
        if (!SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0, ShowWithoutActivation))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal static void HideWindow(IntPtr handle) => ShowWindow(handle, 0);

    public void Dispose() => source.Dispose();

    internal static ProjectionArea? MonitorArea(IntPtr anchor)
    {
        if (anchor == IntPtr.Zero) return null;
        var monitor = MonitorFromWindow(anchor, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return null;
        var bounds = info.Monitor;
        var width = bounds.Right - bounds.Left;
        var height = bounds.Bottom - bounds.Top;
        if (width <= 0 || height <= 0) return null;
        var dpi = GetDpiForWindow(anchor);
        return new ProjectionArea(bounds.Left, bounds.Top, width, height, dpi > 0 ? dpi / 96d : 1);
    }

    private static IntPtr ProcessMessage(IntPtr window, int message, IntPtr value, IntPtr other, ref bool handled)
    {
        switch (message)
        {
            case 0x0084:
                handled = true;
                return new IntPtr(-1);
            case 0x0021:
                handled = true;
                return new IntPtr(3);
            default:
                return IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }

    [DllImport("user32")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint options);

    [DllImport("user32", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int left, int top, int width, int height, uint flags);

    [DllImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);
}
