using System.Buffers;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Gifa.Overlays;

// The window has no redirection bitmap. Only small sprite surfaces are uploaded, and DWM
// samples a single animation for all scrolling comments, independently of the UI dispatcher.
internal sealed partial class DanmakuCompositionWindow : IDisposable
{
    private const int Bgra8Unorm = 87;
    private const int Premultiplied = 1;
    private const int Linear = 1;
    private const int Layered = 0x00080000;
    private const int NoRedirectionBitmap = 0x00200000;
    private const uint LayeredAlpha = 0x2;
    private const double RebaseSeconds = 30;
    private static readonly Guid DxgiDeviceId = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid D2dContextId = new("e8f7fe7a-191c-466d-ad95-975678bda998");
    private static readonly Lazy<ushort> WindowClass = new(RegisterWindowClass);
    private static readonly WindowProcedure WindowProc = ProcessMessage;

    private readonly Dictionary<int, ICompositionVisual> visuals = new();
    private readonly HashSet<int> visible = new();
    private readonly List<int> expired = new();
    private readonly Dictionary<DanmakuSprite, LinkedListNode<SurfaceEntry>> surfaces = new(ReferenceEqualityComparer.Instance);
    private readonly LinkedList<SurfaceEntry> recency = new();
    private readonly double dpi;
    private ProjectionArea area;
    private int cachedPixels;
    private IntPtr handle;
    private ICompositionDesktopDevice device = null!;
    private ICompositionTarget target = null!;
    private ICompositionVisual root = null!;
    private ICompositionVisual scroll = null!;
    private ICompositionEffectGroup effect = null!;
    private int sceneVersion = -1;
    private int resetVersion = -1;
    private int clockVersion = -1;
    private double origin;
    private double lastSpeed;
    private double lastOpacity = double.NaN;
    private bool shown;
    private bool disposed;

    internal DanmakuCompositionWindow(ProjectionArea area)
    {
        this.area = area;
        dpi = area.PixelsPerDip;
        try
        {
            handle = CreateWindowEx(ProjectionWindow.OverlayStyles | Layered | NoRedirectionBitmap,
                new IntPtr(WindowClass.Value), "GIFA 弹幕投影", ProjectionWindow.Popup,
                area.Left, area.Top, area.Width, area.Height, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            if (handle == IntPtr.Zero || !SetLayeredWindowAttributes(handle, 0, 255, LayeredAlpha))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            device = CreateDevice();
            Check(device.CreateTargetForHwnd(handle, 1, out target));
            Check(device.CreateVisual(out root));
            Check(device.CreateVisual(out scroll));
            Check(device.CreateEffectGroup(out effect));
            Check(root.SetClip(new RectF(0, 0, area.Width, area.Height)));
            Check(root.SetBitmapInterpolationMode(Linear));
            Check(root.SetEffect(effect));
            Check(root.AddVisual(scroll, 0, IntPtr.Zero));
            Check(target.SetRoot(root));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Render(ProjectionArea area, DanmakuTrack track, ProjectionClock.Frame frame, long now, int revision, double opacity)
    {
        var dirty = this.area != area;
        if (dirty)
        {
            Check(root.SetClip(new RectF(0, 0, area.Width, area.Height)));
            ProjectionWindow.SetBounds(handle, area);
            this.area = area;
        }
        var reset = resetVersion != track.ResetVersion;
        var rebase = reset || lastSpeed != track.Speed || Math.Abs(frame.Time - origin) > RebaseSeconds;
        if (reset)
        {
            ClearVisuals();
            resetVersion = track.ResetVersion;
        }
        // Keep single-precision composition coordinates local even late in a long video.
        if (rebase) origin = frame.Time;
        if (sceneVersion != track.SceneVersion || rebase)
        {
            SyncVisuals(track, rebase);
            sceneVersion = track.SceneVersion;
            dirty = true;
        }
        if (clockVersion != revision || rebase)
        {
            SetMotion(frame, now, track.Speed);
            clockVersion = revision;
            lastSpeed = track.Speed;
            dirty = true;
        }
        if (lastOpacity != opacity)
        {
            Check(effect.SetOpacity((float)opacity));
            lastOpacity = opacity;
            dirty = true;
        }
        if (dirty) Check(device.Commit());
        if (!shown)
        {
            ProjectionWindow.ShowInactive(handle);
            shown = true;
        }
    }

    internal void Hide()
    {
        if (!shown) return;
        ProjectionWindow.HideWindow(handle);
        shown = false;
        ClearVisuals();
        Check(scroll.SetOffsetX(0));
        Check(device.Commit());
        resetVersion = -1;
    }

    private void SetMotion(ProjectionClock.Frame frame, long now, double speed)
    {
        var start = (origin - frame.Time) * speed * dpi;
        if (frame.Remaining <= 0)
        {
            Check(scroll.SetOffsetX((float)start));
            return;
        }
        var slope = -frame.Rate * speed * dpi;
        Check(device.CreateAnimation(out var animation));
        try
        {
            // On Windows Stopwatch uses QPC. This accounts for dispatcher/commit latency, and
            // the end segment freezes motion at the same stale-sample or duration limit as the clock.
            Check(animation.SetAbsoluteBeginTime(now));
            Check(animation.AddCubic(0, (float)start, (float)slope, 0, 0));
            Check(animation.End(frame.Remaining, (float)(start + slope * frame.Remaining)));
            Check(scroll.SetOffsetXAnimation(animation));
        }
        finally { Release(animation); }
    }

    private void SyncVisuals(DanmakuTrack track, bool rebase)
    {
        visible.Clear();
        foreach (var comment in track.Visible) visible.Add(comment.Id);
        expired.Clear();
        foreach (var id in visuals.Keys)
            if (!visible.Contains(id)) expired.Add(id);
        foreach (var id in expired)
        {
            var visual = visuals[id];
            Check(scroll.RemoveVisual(visual));
            visuals.Remove(id);
            Release(visual);
        }

        foreach (var comment in track.Visible)
        {
            if (!visuals.TryGetValue(comment.Id, out var visual))
            {
                var content = GetSurface(comment.Sprite);
                Check(device.CreateVisual(out visual));
                visuals.Add(comment.Id, visual);
                Check(visual.SetContent(content));
                // A null reference and insertAbove=false puts the newest sprite on top.
                Check(scroll.AddVisual(visual, 0, IntPtr.Zero));
            }
            else if (!rebase) continue;

            var sprite = comment.Sprite;
            Check(visual.SetTransform(new Matrix3x2((float)(sprite.Width * dpi / sprite.Image.PixelWidth), 0,
                0, (float)(sprite.Height * dpi / sprite.Image.PixelHeight),
                (float)(comment.LeftAt(track, origin) * dpi), (float)(comment.Top * dpi))));
        }
    }

    private void ClearVisuals()
    {
        if (visuals.Count == 0) return;
        Check(scroll.RemoveAllVisuals());
        foreach (var visual in visuals.Values) Release(visual);
        visuals.Clear();
    }

    private ICompositionSurface GetSurface(DanmakuSprite sprite)
    {
        if (surfaces.TryGetValue(sprite, out var cached))
        {
            recency.Remove(cached);
            recency.AddLast(cached);
            return cached.Value.Surface;
        }

        var width = (uint)sprite.Image.PixelWidth;
        var height = (uint)sprite.Image.PixelHeight;
        Check(device.CreateSurface(width, height, Bgra8Unorm, Premultiplied, out var surface));
        try { Upload(surface, sprite, width, height); }
        catch { Release(surface); throw; }
        while (recency.First is { } oldest && (surfaces.Count == DanmakuSpriteCache.EntryLimit ||
            cachedPixels + sprite.Pixels > DanmakuSpriteCache.PixelLimit))
        {
            cachedPixels -= oldest.Value.Sprite.Pixels;
            surfaces.Remove(oldest.Value.Sprite);
            recency.RemoveFirst();
            // Active visuals keep their own native reference even after cache eviction.
            Release(oldest.Value.Surface);
        }
        surfaces.Add(sprite, recency.AddLast(new SurfaceEntry(sprite, surface)));
        cachedPixels += sprite.Pixels;
        return surface;
    }

    private static void Upload(ICompositionSurface surface, DanmakuSprite sprite, uint width, uint height)
    {
        var stride = (int)width * 4;
        var pixels = ArrayPool<byte>.Shared.Rent(stride * (int)height);
        try
        {
            sprite.Image.CopyPixels(pixels, stride, 0);
            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                Check(surface.BeginDraw(IntPtr.Zero, D2dContextId, out var context, out var offset));
                IntPtr bitmap = IntPtr.Zero;
                int endDraw;
                try
                {
                    Check(context.CreateBitmap(new SizeU(width, height), pinned.AddrOfPinnedObject(), (uint)stride,
                        new BitmapProperties(Bgra8Unorm, Premultiplied, 96, 96), out bitmap));
                    context.SetDpi(96, 96);
                    context.Clear(IntPtr.Zero);
                    context.DrawBitmap(bitmap, new RectF(offset.X, offset.Y, offset.X + width, offset.Y + height),
                        1, Linear, IntPtr.Zero);
                }
                finally
                {
                    endDraw = surface.EndDraw();
                    if (bitmap != IntPtr.Zero) Marshal.Release(bitmap);
                    Release(context);
                }
                Check(endDraw);
            }
            finally { pinned.Free(); }
        }
        finally { ArrayPool<byte>.Shared.Return(pixels); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (handle != IntPtr.Zero)
        {
            DestroyWindow(handle);
            handle = IntPtr.Zero;
        }
        foreach (var visual in visuals.Values) Release(visual);
        visuals.Clear();
        foreach (var entry in recency) Release(entry.Surface);
        surfaces.Clear();
        recency.Clear();
        Release(effect);
        Release(scroll);
        Release(root);
        Release(target);
        Release(device);
    }

    private static ICompositionDesktopDevice CreateDevice()
    {
        const int hardware = 1, bgraSupport = 0x20, sdkVersion = 7;
        IntPtr d3d = IntPtr.Zero, dxgi = IntPtr.Zero, d2d = IntPtr.Zero;
        try
        {
            Check(D3D11CreateDevice(IntPtr.Zero, hardware, IntPtr.Zero, bgraSupport,
                IntPtr.Zero, 0, sdkVersion, out d3d, IntPtr.Zero, IntPtr.Zero));
            Check(Marshal.QueryInterface(d3d, in DxgiDeviceId, out dxgi));
            Check(D2D1CreateDevice(dxgi, IntPtr.Zero, out d2d));
            Check(DCompositionCreateDevice2(d2d, typeof(ICompositionDesktopDevice).GUID, out var composition));
            return composition;
        }
        finally
        {
            if (d2d != IntPtr.Zero) Marshal.Release(d2d);
            if (dxgi != IntPtr.Zero) Marshal.Release(dxgi);
            if (d3d != IntPtr.Zero) Marshal.Release(d3d);
        }
    }

    private static ushort RegisterWindowClass()
    {
        var definition = new WndClass
        {
            Procedure = WindowProc,
            Instance = GetModuleHandle(null),
            ClassName = "Gifa.DanmakuComposition"
        };
        var atom = RegisterClass(ref definition);
        if (atom == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return atom;
    }

    private static IntPtr ProcessMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam) => message switch
    {
        0x0084 => new IntPtr(-1), // HTTRANSPARENT
        0x0021 => new IntPtr(3),  // MA_NOACTIVATE
        _ => DefWindowProc(window, message, wParam, lParam)
    };

    private static void Check(int result, [CallerArgumentExpression(nameof(result))] string? operation = null)
    {
        if (result < 0) throw new COMException(operation, result);
    }

    private static void Release(object? value)
    {
        if (value is not null) Marshal.ReleaseComObject(value);
    }

    private sealed record SurfaceEntry(DanmakuSprite Sprite, ICompositionSurface Surface);
}
