using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using Gifa.Core;

namespace Gifa.Playback;

internal readonly record struct PlaybackRects(Rectangle Top, Rectangle Stage, Rectangle Bottom, double PixelsPerDip);

internal sealed class NativeVideoWindow : IDisposable
{
    internal const int TitleHeight = 30;
    internal const int AddressHeight = 39;
    internal const int FooterHeight = 34;
    private const string ClassName = "GIFA.CSharp.Video.Host";
    private const long Popup = 0x80000000L;
    private const long ResizeFrame = 0x00040000L;
    private const long SystemMenu = 0x00080000L;
    private const long MinimizeBox = 0x00020000L;
    private const long MaximizeBox = 0x00010000L;
    private const long MaximizedStyle = 0x01000000L;
    private const long ClipChildren = 0x02000000L;
    private const long VisibleStyle = 0x10000000L;
    private const long MinimizedStyle = 0x20000000L;
    private const long Layered = 0x80000;
    private const long Transparent = 0x20;
    private const long NoActivate = 0x08000000;
    private const int NonClientRenderingPolicy = 2;
    private const int NonClientRenderingDisabled = 1;
    private const int BorderColorAttribute = 34;
    private const int NoBorderColor = unchecked((int)0xFFFFFFFE);
    private static readonly Dictionary<IntPtr, NativeVideoWindow> Instances = new();
    private static readonly WindowProc MessageCallback = Dispatch;
    private static bool registered;
    private bool closed;
    private bool addressOpen = true;
    private WindowBounds? beforeImmersion;
    private WindowBounds? beforeDual;
    private bool positioning;
    private WindowBounds? lastNormalBounds;
    private long beforeStyle;
    private bool pinned = true;
    private (int Width, int Height, int Radius) lastRegion;

    internal event Action? GeometryChanged;
    internal event Action? VisibilityChanged;
    internal event Action? Closed;
    public IntPtr Handle { get; private set; }
    public bool Immersive => beforeImmersion is not null;
    internal bool Maximized => !closed && IsZoomed(Handle);
    public bool DualScreen { get; private set; }
    public bool Visible => !closed && Handle != IntPtr.Zero && IsWindowVisible(Handle) && !IsIconic(Handle);
    public bool PassThrough => !closed && (GetWindowLongPtr(Handle, -20).ToInt64() & (Layered | Transparent)) == (Layered | Transparent);
    internal bool IsForeground => !closed && GetForegroundWindow() == Handle;
    private double Scale => Math.Max(96u, GetDpiForWindow(Handle)) / 96d;
    public Rectangle ContentBounds => ChromeBounds.Stage;

    internal PlaybackRects ChromeBounds
    {
        get
        {
            var scale = Scale;
            if (Handle == IntPtr.Zero || !GetClientRect(Handle, out var rect) || rect.Width <= 0 || rect.Height <= 0)
                return new(Rectangle.Empty, Rectangle.Empty, Rectangle.Empty, scale);
            if (Immersive) return new(Rectangle.Empty, new(0, 0, rect.Width, rect.Height), Rectangle.Empty, scale);
            if (DualScreen)
            {
                var barWidth = Math.Min(rect.Width, Pixels(896, scale));
                var barHeight = Pixels(FooterHeight + 8, scale);
                return new(Rectangle.Empty, new(0, 0, rect.Width, rect.Height),
                    new((rect.Width - barWidth) / 2, Math.Max(0, rect.Height - barHeight - Pixels(20, scale)), barWidth, barHeight), scale);
            }
            var edge = Maximized ? 0 : Pixels(1, scale);
            var width = Math.Max(0, rect.Width - 2 * edge);
            var height = Math.Max(0, rect.Height - 2 * edge);
            var topHeight = Math.Min(height, Pixels(TitleHeight + (addressOpen ? AddressHeight : 0), scale));
            var bottomHeight = Math.Min(height - topHeight, Pixels(FooterHeight, scale));
            return new(new(edge, edge, width, topHeight),
                new(edge, edge + topHeight, width, height - topHeight - bottomHeight),
                new(edge, edge + height - bottomHeight, width, bottomHeight), scale);
        }
    }

    public NativeVideoWindow(WindowBounds? saved, IntPtr near)
    {
        var module = GetModuleHandle(null);
        if (!registered)
        {
            var background = CreateSolidBrush(0x002B2423);
            var registration = new WindowClass
            {
                Style = 0x0008, // CS_DBLCLKS
                Procedure = MessageCallback, Instance = module, Cursor = LoadCursor(IntPtr.Zero, (IntPtr)32512),
                Background = background != IntPtr.Zero ? background : GetStockObject(4), Name = ClassName
            };
            if (RegisterClass(ref registration) == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (background != IntPtr.Zero) DeleteObject(background);
                throw new Win32Exception(error);
            }
            registered = true;
        }
        var work = GetScreen(near).Work;
        var scale = Math.Max(96u, near == IntPtr.Zero ? GetDpiForSystem() : GetDpiForWindow(near)) / 96d;
        var width = Math.Min(work.Width, Pixels(896, scale));
        var height = Math.Min(work.Height, (int)Math.Round(width * 9d / 16) + Pixels(TitleHeight + FooterHeight, scale));
        var left = Math.Max(work.Left, work.Right - width - Pixels(40, scale));
        var top = Math.Min(work.Bottom - height, work.Top + Pixels(60, scale));
        if (saved is { Width: >= 240 and <= 8192, Height: >= 150 and <= 8192,
                X: >= -64000 and <= 64000, Y: >= -64000 and <= 64000 })
        {
            var savedRect = new NativeRect { Left = (int)saved.X, Top = (int)saved.Y,
                Right = (int)(saved.X + saved.Width), Bottom = (int)(saved.Y + saved.Height) };
            if (MonitorFromRect(ref savedRect, 0) != IntPtr.Zero)
            {
                width = (int)saved.Width;
                height = (int)saved.Height;
                left = (int)saved.X;
                top = (int)saved.Y;
            }
        }
        var style = unchecked((uint)(Popup | ResizeFrame | SystemMenu | MinimizeBox | MaximizeBox | ClipChildren));
        Handle = CreateWindowEx(0, ClassName, "GIFA · 视频浮窗", style, left, top,
            width, height, IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
        if (Handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError());
        Instances.Add(Handle, this);
        lastNormalBounds = new(left, top, width, height);
        _ = DwmSetWindowAttribute(Handle, NonClientRenderingPolicy, NonClientRenderingDisabled, sizeof(int));
        _ = DwmSetWindowAttribute(Handle, BorderColorAttribute, NoBorderColor, sizeof(int));
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x37);
        UpdateRegion();
    }

    public void Show()
    {
        if (closed) return;
        // SW_SHOWNA preserves maximization when reopening a hidden window or changing parts.
        if (!Visible) ShowWindow(Handle, IsIconic(Handle) ? 9 : 8);
        SetPinned(pinned);
        VisibilityChanged?.Invoke();
    }

    public void Hide()
    {
        if (closed) return;
        ShowWindow(Handle, 0);
        VisibilityChanged?.Invoke();
    }

    internal void Minimize()
    {
        if (!closed) ShowWindow(Handle, 7);
    }

    internal void ToggleMaximize()
    {
        if (closed || Immersive || DualScreen || PassThrough) return;
        ShowWindow(Handle, Maximized ? 9 : 3); // SW_RESTORE / SW_MAXIMIZE
    }

    internal void ActivateForInput()
    {
        if (Visible && !PassThrough && !IsForeground) SetForegroundWindow(Handle);
    }

    internal void SetAddressOpen(bool value)
    {
        if (closed || addressOpen == value) return;
        addressOpen = value;
        GeometryChanged?.Invoke();
    }

    public void SetTitle(string title)
    {
        if (!closed) SetWindowText(Handle, string.IsNullOrWhiteSpace(title) ? "GIFA · 视频浮窗" : title + " · GIFA");
    }

    public void SetPinned(bool value)
    {
        pinned = value;
        if (!closed) SetWindowPos(Handle, (IntPtr)(DualScreen || pinned ? -1 : -2), 0, 0, 0, 0, 0x13);
    }

    public bool SetPresentation(bool pass, double opacity)
    {
        if (closed) return false;
        var old = GetWindowLongPtr(Handle, -20).ToInt64();
        var alpha = (byte)Math.Round(Math.Clamp(opacity, 0.1, 1) * 255);
        var layered = pass || alpha < 255;
        var next = old & ~(Layered | Transparent | NoActivate);
        if (layered) next |= Layered;
        if (pass) next |= Transparent | NoActivate;
        if (DualScreen) next |= NoActivate;
        if (next != old) SetWindowLongPtr(Handle, -20, (IntPtr)next);
        if (layered && !SetLayeredWindowAttributes(Handle, 0, alpha, 2))
        {
            if (next != old) SetWindowLongPtr(Handle, -20, (IntPtr)old);
            return false;
        }
        if (IsWindowEnabled(Handle) == pass) EnableWindow(Handle, !pass);
        return PassThrough == pass && IsWindowEnabled(Handle) != pass &&
            (!DualScreen || (GetWindowLongPtr(Handle, -20).ToInt64() & (Layered | Transparent | NoActivate)) == NoActivate);
    }

    // Only normal WM_MOVE/WM_SIZE events update the bounds persisted for the next launch.
    public WindowBounds? SaveBounds() => lastNormalBounds;

    private WindowBounds? CurrentBounds() => !closed && GetWindowRect(Handle, out var rect)
        ? new(rect.Left, rect.Top, rect.Width, rect.Height) : null;

    public bool SetDualScreen(Rectangle? target)
    {
        if (closed || Immersive) return false;
        var success = true;
        if (target is { } screen)
        {
            if (screen.Width <= 0 || screen.Height <= 0) return false;
            if (!DualScreen)
            {
                beforeDual = IsIconic(Handle) ? lastNormalBounds : CurrentBounds();
                if (beforeDual is null) return false;
                beforeStyle = GetWindowLongPtr(Handle, -16).ToInt64() & ~MinimizedStyle;
            }
            DualScreen = true;
            if (IsIconic(Handle)) ShowWindow(Handle, 4);
            // Retain the maximized state and OS restore rectangle, as in immersion mode.
            SetWindowLongPtr(Handle, -16, (IntPtr)(Popup | ClipChildren | (beforeStyle & MaximizedStyle) |
                (GetWindowLongPtr(Handle, -16).ToInt64() & VisibleStyle)));
            if (SetWindowRgn(Handle, IntPtr.Zero, true) == 0) return false;
            lastRegion = default;
            var full = new WindowBounds(screen.X, screen.Y, screen.Width, screen.Height);
            SetBounds(full);
            SetPinned(pinned);
            if (CurrentBounds() != full || (GetWindowLongPtr(Handle, -16).ToInt64() & ResizeFrame) != 0) return false;
        }
        else if (beforeDual is { } saved)
        {
            DualScreen = false;
            var style = (beforeStyle & ~VisibleStyle) | (GetWindowLongPtr(Handle, -16).ToInt64() & VisibleStyle);
            SetWindowLongPtr(Handle, -16, (IntPtr)style);
            var restored = VisibleBounds(saved);
            SetBounds(restored);
            SetPinned(pinned);
            success = CurrentBounds() == restored && (GetWindowLongPtr(Handle, -16).ToInt64() & ResizeFrame) != 0;
            beforeDual = null;
            UpdateRegion();
        }
        GeometryChanged?.Invoke();
        return success;
    }

    // The previous floating monitor may itself have been disconnected.
    private WindowBounds VisibleBounds(WindowBounds saved)
    {
        var title = new NativeRect { Left = (int)saved.X, Top = (int)saved.Y,
            Right = (int)(saved.X + saved.Width), Bottom = (int)saved.Y + TitleHeight };
        var monitor = MonitorFromRect(ref title, 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) &&
            Math.Min(title.Right, info.Monitor.Right) - Math.Max(title.Left, info.Monitor.Left) >= 100 &&
            Math.Min(title.Bottom, info.Monitor.Bottom) - Math.Max(title.Top, info.Monitor.Top) >= 16) return saved;
        var work = GetScreen(Handle).Work;
        return new(work.Left, work.Top, Math.Min(saved.Width, work.Width), Math.Min(saved.Height, work.Height));
    }

    public void SetImmersion(bool on, double aspect)
    {
        if (closed || DualScreen) return;
        if (on)
        {
            if (beforeImmersion is null)
            {
                beforeImmersion = IsIconic(Handle) ? lastNormalBounds : CurrentBounds();
                if (beforeImmersion is null) return;
                beforeStyle = GetWindowLongPtr(Handle, -16).ToInt64();
                // Keep WS_MAXIMIZE so the fitted video never becomes the OS restore rectangle.
                SetWindowLongPtr(Handle, -16, (IntPtr)(Popup | ClipChildren | (beforeStyle & (VisibleStyle | MaximizedStyle))));
            }
            FitImmersion(aspect);
        }
        else if (beforeImmersion is { } original)
        {
            beforeImmersion = null;
            var style = (beforeStyle & ~VisibleStyle) | (GetWindowLongPtr(Handle, -16).ToInt64() & VisibleStyle);
            SetWindowLongPtr(Handle, -16, (IntPtr)style);
            SetBounds(original);
        }
        UpdateRegion();
        GeometryChanged?.Invoke();
    }

    public void FitImmersion(double aspect)
    {
        if (beforeImmersion is not { } original || closed || !double.IsFinite(aspect) || aspect is < 0.2 or > 6) return;
        var screen = GetScreen(Handle);
        var width = Math.Min(original.Width, original.Height * aspect);
        var height = Math.Min(original.Height, original.Width / aspect);
        var left = original.X + (original.Width - width) / 2;
        var top = original.Y + (original.Height - height) / 2;
        if (!Maximized)
        {
            if (Near(original.X, screen.Work.Left) || Near(original.X, screen.Monitor.Left)) left = original.X;
            if (Near(original.X + original.Width, screen.Work.Right) || Near(original.X + original.Width, screen.Monitor.Right)) left = original.X + original.Width - width;
            if (Near(original.Y, screen.Work.Top) || Near(original.Y, screen.Monitor.Top)) top = original.Y;
            if (Near(original.Y + original.Height, screen.Work.Bottom) || Near(original.Y + original.Height, screen.Monitor.Bottom)) top = original.Y + original.Height - height;
        }
        SetBounds(new WindowBounds(left, top, width, height));
    }

    private static bool Near(double left, double right) => Math.Abs(left - right) <= 10;
    private static int Pixels(double dips, double scale) => (int)Math.Round(dips * scale);

    private void SetBounds(WindowBounds bounds)
    {
        positioning = true;
        try
        {
            SetWindowPos(Handle, IntPtr.Zero, (int)Math.Round(bounds.X), (int)Math.Round(bounds.Y),
                (int)Math.Round(bounds.Width), (int)Math.Round(bounds.Height), 0x34);
        }
        finally { positioning = false; }
    }

    internal static Point ScreenPoint(IntPtr lParam) => new(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));
    internal static bool GetCursor(out Point point) => GetCursorPos(out point);
    public bool CursorInside() => Visible && GetWindowRect(Handle, out var rect) && GetCursor(out var point) &&
        point.X >= rect.Left && point.X < rect.Right && point.Y >= rect.Top && point.Y < rect.Bottom;
    internal bool OwnsScreenPoint(Point point)
    {
        var hit = WindowFromPoint(point);
        return hit == Handle || (hit != IntPtr.Zero && GetAncestor(hit, 2) == Handle);
    }

    internal int ResizeHit(Point point)
    {
        if (Immersive || DualScreen || Maximized || !GetWindowRect(Handle, out var rect)) return 1;
        var edge = Math.Max(2, Pixels(4, Scale));
        var x = point.X - rect.Left;
        var y = point.Y - rect.Top;
        var left = x < edge;
        var top = y < edge;
        var right = x >= rect.Width - edge;
        var bottom = y >= rect.Height - edge;
        var grip = Pixels(15, Scale);
        if (x >= rect.Width - grip && y >= rect.Height - grip) return 17;
        if (top) return left ? 13 : right ? 14 : 12;
        if (bottom) return left ? 16 : right ? 17 : 15;
        return left ? 10 : right ? 11 : 1;
    }

    private void UpdateRegion()
    {
        if (DualScreen || IsIconic(Handle) || !GetWindowRect(Handle, out var rect)) return;
        if (Maximized && !Immersive)
        {
            if (lastRegion != default && SetWindowRgn(Handle, IntPtr.Zero, true) != 0) lastRegion = default;
            return;
        }
        var radius = Pixels(8, Scale);
        var next = (rect.Width, rect.Height, radius);
        if (lastRegion == next) return;
        var region = CreateRoundRectRgn(0, 0, rect.Width + 1, rect.Height + 1, radius * 2, radius * 2);
        if (region == IntPtr.Zero) return;
        if (SetWindowRgn(Handle, region, true) != 0) lastRegion = next;
        else DeleteObject(region);
    }

    private IntPtr ProcessMessage(int message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case 0x0083:
            case 0x0085:
                return IntPtr.Zero;
            case 0x0086:
                return DefWindowProc(Handle, message, wParam, new IntPtr(-1));
            case 0x0084:
                if (PassThrough) return new(-1);
                var point = ScreenPoint(lParam);
                var edge = ResizeHit(point);
                if (edge != 1) return new(edge);
                return !Immersive && !DualScreen && GetWindowRect(Handle, out var rect) && point.Y - rect.Top < Pixels(TitleHeight + 1, Scale)
                    ? new(2) : new(1);
            case 0x0021: return new(3);
            case 0x00A3 when wParam == (IntPtr)2: // WM_NCLBUTTONDBLCLK on HTCAPTION
                ToggleMaximize();
                return IntPtr.Zero;
            case 0x0024:
                if (Immersive || DualScreen) break;
                var minmax = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                // Our non-client area is removed; the default thick frame would cut off the toolbar.
                var screen = GetScreen(Handle);
                minmax.MaxPosition = new(screen.Work.Left - screen.Monitor.Left, screen.Work.Top - screen.Monitor.Top);
                minmax.MaxSize = new(screen.Work.Width, screen.Work.Height);
                minmax.MinTrack = new(Pixels(240, Scale), Pixels(150, Scale));
                Marshal.StructureToPtr(minmax, lParam, false);
                return IntPtr.Zero;
            case 0x0003:
            case 0x0005:
                if (!Immersive && !DualScreen && !Maximized && !IsIconic(Handle)) lastNormalBounds = CurrentBounds();
                if (message == 0x0005) UpdateRegion();
                GeometryChanged?.Invoke();
                if (message == 0x0005) VisibilityChanged?.Invoke();
                break;
            case 0x02E0:
                var bounds = Marshal.PtrToStructure<NativeRect>(lParam);
                // Explicit monitor and restore rectangles are already in physical pixels.
                if (!positioning && !DualScreen) SetBounds(new WindowBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
                UpdateRegion();
                GeometryChanged?.Invoke();
                return IntPtr.Zero;
            case 0x0010:
                Dispose();
                return IntPtr.Zero;
        }
        return DefWindowProc(Handle, message, wParam, lParam);
    }

    private static IntPtr Dispatch(IntPtr handle, int message, IntPtr wParam, IntPtr lParam)
    {
        var window = Instances.GetValueOrDefault(handle);
        if (window is null) return DefWindowProc(handle, message, wParam, lParam);
        try { return window.ProcessMessage(message, wParam, lParam); }
        catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); return DefWindowProc(handle, message, wParam, lParam); }
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        Instances.Remove(Handle);
        try { Closed?.Invoke(); }
        finally
        {
            DestroyWindow(Handle);
            Handle = IntPtr.Zero;
        }
    }

    private static MonitorInfo GetScreen(IntPtr window)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromWindow(window, 2), ref info)) return info;
        info.Monitor = info.Work = new NativeRect { Right = 1280, Bottom = 720 };
        return info;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr WindowProc(IntPtr window, int message, IntPtr value, IntPtr other);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public WindowProc Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string? Menu, Name;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct MinMaxInfo { public Point Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }

    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("gdi32")] private static extern IntPtr GetStockObject(int index);
    [DllImport("gdi32")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32")] private static extern bool DeleteObject(IntPtr objectHandle);
    [DllImport("user32")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
    [DllImport("user32", EntryPoint = "LoadCursorW")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursor);
    [DllImport("user32", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClass(ref WindowClass value);
    [DllImport("user32", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint extended, string className, string title, uint style, int left, int top, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32", EntryPoint = "DefWindowProcW")] private static extern IntPtr DefWindowProc(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32")] private static extern bool EnableWindow(IntPtr window, bool enabled);
    [DllImport("user32")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32", EntryPoint = "SetWindowTextW", CharSet = CharSet.Unicode)] private static extern bool SetWindowText(IntPtr window, string title);
    [DllImport("user32")] private static extern bool GetClientRect(IntPtr window, out NativeRect rect);
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int left, int top, int width, int height, uint flags);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
    [DllImport("user32")] private static extern bool SetLayeredWindowAttributes(IntPtr window, uint color, byte alpha, uint flags);
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32")] private static extern uint GetDpiForSystem();
    [DllImport("user32")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint options);
    [DllImport("user32")] private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint options);
    [DllImport("user32", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
