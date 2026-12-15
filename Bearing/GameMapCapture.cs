using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Gifa.Input;

namespace Gifa.Bearing;

internal static class GameMapCapture
{
    private const string Unavailable = "兼容取样无法读取游戏窗口。请试用无边框窗口或手动摆放。";
    private const string Changed = "取样时游戏窗口或显示器发生变化，请保持窗口不动后重试。";

    internal readonly record struct Target(nint Window, uint Process, Rectangle Client, Rectangle Display)
    {
        internal Rectangle Area(Rectangle? expectedScreen)
        {
            if (expectedScreen.HasValue && expectedScreen.Value != Display)
                throw new InvalidOperationException("原神不在选定的游戏屏幕上，请检查显示器设置。");
            int size = (int)Math.Min(Client.Height * 38L / 100, Client.Width * 32L / 100);
            if (size < 96 || size > 4096)
                throw new InvalidOperationException("游戏窗口尺寸不适合自动标定，请调整窗口大小。");
            var area = new Rectangle(Client.Left, Client.Top, size, size);
            if (!Display.Contains(area))
                throw new InvalidOperationException("游戏左上角超出屏幕，请将小地图完整移入游戏屏幕。");
            return area;
        }

        internal void Confirm(Target current)
        {
            if (current != this) throw new InvalidOperationException(Changed);
        }
    }

    internal static Target Snapshot(nint expectedWindow)
    {
        var target = CurrentGame();
        if (target.Window != expectedWindow) throw new InvalidOperationException(Changed);
        return target;
    }

    internal static async Task<RgbaSquare> CaptureAsync(Target target, Rectangle? expectedScreen,
        bool compatibility, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var area = target.Area(expectedScreen);
        ConfirmCurrent(target);
        // A failed capture never initiates a second capture or silently changes the source.
        var frame = compatibility ? ReadClient(target, area) :
            await WindowMapCapture.CaptureAsync(target, area.Width, token);
        token.ThrowIfCancellationRequested();
        ConfirmCurrent(target);
        if (frame.Edge != area.Width || frame.Pixels.Length != area.Width * area.Width * 4)
            throw new InvalidOperationException(Changed);
        return frame;
    }

    private static RgbaSquare ReadClient(Target target, Rectangle area)
    {
        try
        {
            int size = area.Width;
            using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppRgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                var destination = graphics.GetHdc();
                try
                {
                    RequireClear(target.Window, area);
                    target.Confirm(CurrentGame());
                    // Always use a fresh client DC on the verified game HWND. No desktop fallback.
                    const uint dcxCache = 2, sourceCopy = 0x00CC0020;
                    var source = GetDCEx(target.Window, 0, dcxCache);
                    if (source == 0) throw new InvalidOperationException(Unavailable);
                    try
                    {
                        if (WindowFromDC(source) != target.Window || !GameForeground.IsActive(target.Window))
                            throw new InvalidOperationException(Changed);
                        if (!BitBlt(destination, 0, 0, size, size, source, 0, 0, sourceCopy))
                            throw new InvalidOperationException(Unavailable);
                    }
                    finally { ReleaseDC(target.Window, source); }
                    target.Confirm(CurrentGame());
                    RequireClear(target.Window, area);
                }
                finally { graphics.ReleaseHdc(destination); }
            }
            return ReadPixels(bitmap);
        }
        catch (Exception error) when (error is ExternalException or ArgumentException or OutOfMemoryException)
        {
            throw new InvalidOperationException(Unavailable, error);
        }
    }

    internal static void ConfirmCurrent(Target target) => target.Confirm(CurrentGame());

    private static Target CurrentGame()
    {
        var window = GameForeground.GetForegroundWindow();
        if (!GameForeground.IsActive(window) || !IsWindowVisible(window) || IsIconic(window) || Cloaked(window))
            throw new InvalidOperationException("请在倒计时结束前切回原神，并保持小地图可见。");
        var origin = new Point();
        if (GetWindowThreadProcessId(window, out uint pid) == 0 || pid == 0 ||
            !GetClientRect(window, out var client) || !ClientToScreen(window, ref origin))
            throw new InvalidOperationException(Changed);
        return new(window, pid, new Rectangle(origin.X, origin.Y, client.Right, client.Bottom),
            Screen.FromHandle(window).Bounds);
    }

    // Inspect entire rectangles, including click-through overlays that a point hit-test can miss.
    private static void RequireClear(nint window, Rectangle area)
    {
        const uint previous = 3, child = 5, next = 2;
        CheckWindows(previous, previous);
        CheckWindows(child, next);

        void CheckWindows(uint first, uint step)
        {
            nint current = window;
            for (int i = 0; i < 1024; i++)
            {
                current = GetWindow(current, i == 0 ? first : step);
                if (current == 0)
                {
                    if (Marshal.GetLastPInvokeError() != 0) throw new InvalidOperationException(Changed);
                    return;
                }
                if (!IsWindowVisible(current) || IsIconic(current) || (first == previous && Cloaked(current))) continue;
                if (!GetWindowRect(current, out var rect)) throw new InvalidOperationException(Changed);
                RequireUncovered(area, Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom));
            }
            throw new InvalidOperationException(Changed);
        }
    }

    internal static void RequireUncovered(Rectangle area, Rectangle other)
    {
        if (other.Width > 0 && other.Height > 0 && area.IntersectsWith(other))
            throw new InvalidOperationException("兼容取样区与其他窗口重叠。请移开悬浮窗，或用「自动对齐游戏」。");
    }

    private static bool Cloaked(nint window) =>
        DwmGetWindowAttribute(window, 14, out int value, sizeof(int)) == 0 && value != 0;

    private static RgbaSquare ReadPixels(Bitmap bitmap)
    {
        int size = bitmap.Width, stride = size * 4;
        var pixels = new byte[stride * size];
        var data = bitmap.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < size; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * stride, stride);
        }
        finally { bitmap.UnlockBits(data); }
        ConvertBgrx(pixels);
        return new(pixels, size);
    }

    internal static void ConvertBgrx(Span<byte> pixels)
    {
        bool visible = false;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            pixels[i + 3] = 255;
            visible |= (pixels[i] | pixels[i + 1] | pixels[i + 2]) > 7;
        }
        if (!visible) throw new InvalidOperationException("游戏窗口返回黑帧。请切换到无边框窗口后重试，或手动摆放。");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool IsIconic(nint window);
    [DllImport("user32", SetLastError = true)] private static extern nint GetWindow(nint window, uint relation);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32")] private static extern nint GetDCEx(nint window, nint region, uint flags);
    [DllImport("user32")] private static extern nint WindowFromDC(nint dc);
    [DllImport("user32")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32")] private static extern bool BitBlt(nint destination, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);
}
