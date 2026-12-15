// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Gifa.Input;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace Gifa.Bearing;

// One background read per caller tick. Keep a single WGC session between reads
// to avoid repeatedly blinking the system capture border. Never capture a monitor.
internal sealed class FollowCapture : IDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private int disposed;
    private GameMapCapture.Target target;
    private Rectangle bounds, crop;
    private nint device, context;
    private IDirect3DDevice? direct3D;
    private Direct3D11CaptureFramePool? pool;
    private GraphicsCaptureSession? session;
    internal string LastIssue { get; private set; } = "";
    internal double RimScore { get; private set; }
    internal bool WeakRim { get; private set; }

    // Only the in-process Forms fixture can substitute for the foreground game.
    // Bounds still verifies the actual HWND owner and client geometry on every read.
    private readonly GameMapCapture.Target? fixture;
    private readonly Action? fixtureStarted;

    internal FollowCapture() { }

    internal FollowCapture(System.Windows.Forms.Form window, Action started)
    {
        fixture = new GameMapCapture.Target(window.Handle, (uint)Environment.ProcessId,
            window.RectangleToScreen(window.ClientRectangle), System.Windows.Forms.Screen.FromHandle(window.Handle).Bounds);
        WindowMapCapture.Bounds(fixture.Value);
        fixtureStarted = started;
    }

    private byte[]? Miss(string reason)
    {
        LastIssue = reason;
        return null;
    }

    internal byte[]? Read(nint expectedWindow, MarkerPlacement placement, Rectangle? expectedScreen, CancellationToken token)
    {
        LastIssue = "";
        RimScore = 0;
        WeakRim = false;
        token.ThrowIfCancellationRequested();
        if (!Monitor.TryEnter(gate)) return Miss("上次游戏取样尚未完成");
        try
        {
            if (Volatile.Read(ref disposed) != 0) return Miss("游戏取样已停止");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(1));
            var stop = deadline.Token;
            bool keep = false;
            string timeout = "启动游戏窗口捕获超时";
            try
            {
                stop.ThrowIfCancellationRequested();
                var current = fixture ?? GameMapCapture.Snapshot(expectedWindow);
                if (current.Window != expectedWindow) return Miss("游戏窗口已变化");
                if (expectedScreen != null && current.Display != expectedScreen)
                    throw new ArgumentException("原神不在选定的游戏屏幕上，请检查显示器设置。",nameof(expectedScreen));
                var area = current.Area(expectedScreen);
                if (!MapPatch.Fits(area, placement)) return Miss("标记超出游戏取样区域，请重新对齐");
                long start = Stopwatch.GetTimestamp();
                if (session == null) Open(current, area.Width, stop);
                else target.Confirm(current);
                timeout = "未收到游戏窗口新画面，请尝试无边框窗口";
                var frame = NextFrame(start, stop);
                timeout = "识别游戏小地图超时";
                var result = MapPatch.Game(frame, area, placement, out string issue, out double rimScore, out bool weakRim);
                Confirm(stop);
                RimScore = rimScore;
                WeakRim = weakRim;
                keep = true; // Missing HUD is a valid observation. No need to restart WGC.
                return result ?? Miss(issue);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                return Miss(lifetime.IsCancellationRequested ? "游戏取样已停止" : timeout);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070005))
            {
                LastIssue = "系统拒绝了游戏窗口捕获权限。";
                throw new InvalidOperationException(LastIssue, ex);
            }
            catch (InvalidOperationException ex)
            {
                return Miss(fixture == null && !GameForeground.IsActive(expectedWindow)
                    ? "请保持原神在前台并露出小地图" : ex.Message);
            }
            catch (ArgumentException ex) when (ex.ParamName == nameof(expectedScreen))
            {
                LastIssue = "请将原神移到选定的游戏屏，或重新选屏。";
                throw new InvalidOperationException(LastIssue, ex);
            }
            catch (Exception ex) when (ex is ExternalException or NotSupportedException or ArgumentException)
            {
                LastIssue = $"系统无法捕获游戏窗口（0x{ex.HResult:X8}）。";
                throw new InvalidOperationException(LastIssue, ex);
            }
            finally
            {
                if (!keep) Close();
            }
        }
        finally { Monitor.Exit(gate); }
    }

    private void Open(GameMapCapture.Target current, int side, CancellationToken stop)
    {
        if (!GraphicsCaptureSession.IsSupported()) throw new PlatformNotSupportedException();
        target = current;
        bounds = WindowMapCapture.Bounds(target);
        Confirm(stop);
        var item = WindowMapCapture.CreateItem(target.Window);
        var extent = item.Size;
        crop = WindowMapCapture.ClientCrop(bounds, target.Client, new Size(extent.Width, extent.Height), side);
        Marshal.ThrowExceptionForHR(WindowMapCapture.D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7,
            out device, out _, out context));
        direct3D = WindowMapCapture.WrapDevice(device);
        pool = Direct3D11CaptureFramePool.CreateFreeThreaded(direct3D,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, extent);
        session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        Confirm(stop);
        session.StartCapture();
        fixtureStarted?.Invoke();
    }

    private void Confirm(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (fixture == null) GameMapCapture.ConfirmCurrent(target);
        if (WindowMapCapture.Bounds(target) != bounds) throw new InvalidOperationException("游戏窗口边框已变化");
        stop.ThrowIfCancellationRequested();
    }

    private RgbaSquare NextFrame(long start, CancellationToken stop)
    {
        // The first frame can arrive inside StartCapture. Use this read's
        // start time so we accept it, but never reuse frames from earlier ticks.
        while (true)
        {
            Confirm(stop);
            using var frame = pool!.TryGetNextFrame();
            if (frame == null)
            {
                stop.WaitHandle.WaitOne(5);
                continue;
            }
            if (frame.ContentSize.Width != bounds.Width || frame.ContentSize.Height != bounds.Height)
                throw new InvalidOperationException("游戏窗口捕获尺寸已变化，请尝试无边框窗口");
            // As in MapPair, discard all frames queued between samples.
            TimeSpan? stamp = frame.SystemRelativeTime;
            if (!stamp.HasValue) throw new InvalidOperationException("游戏窗口画面缺少时间戳");
            if (!Fresh(stamp, start, Stopwatch.GetTimestamp())) continue;
            using var surface = frame.Surface;
            var pixels = WindowMapCapture.ReadCrop(device, context, surface, crop, stop);
            Confirm(stop);
            GameMapCapture.ConvertBgrx(pixels);
            return new RgbaSquare(pixels, crop.Width);
        }
    }

    internal static bool Fresh(TimeSpan? stamp, long start, long now)
    {
        if (stamp is not { } time || time.Ticks < 0) return false;
        Int128 ticks = (Int128)time.Ticks * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
        return ticks >= start && ticks <= now;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        // Don't block the dispatcher or race a GPU copy. The worker exits its
        // cancellable wait before the frame pool and COM pointers are released.
        _ = Task.Run(() =>
        {
            lock (gate)
            {
                try { Close(); }
                finally { lifetime.Dispose(); }
            }
        });
    }

    private void Close()
    {
        var oldSession = session;
        var oldPool = pool;
        var oldDevice = direct3D;
        session = null;
        pool = null;
        direct3D = null;
        try
        {
            using (oldDevice)
            using (oldPool)
                oldSession?.Dispose();
        }
        catch (Exception ex) when (ex is ExternalException or ObjectDisposedException) { }
        finally
        {
            if (context != 0) Marshal.Release(Interlocked.Exchange(ref context, 0));
            if (device != 0) Marshal.Release(Interlocked.Exchange(ref device, 0));
        }
    }
}
