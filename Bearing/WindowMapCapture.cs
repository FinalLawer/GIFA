using System.Drawing;
using System.Runtime.InteropServices;
using Gifa.Input;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Gifa.Bearing;

internal static class WindowMapCapture
{
    private const string Changed = "游戏窗口或边框位置已变化，请保持窗口不动后重试。";
    private const string Mismatch = "系统捕获尺寸与游戏窗口不一致，请试用无边框窗口。";

    internal static Task<RgbaSquare> CaptureAsync(GameMapCapture.Target target, int size, CancellationToken token,
        Func<bool>? stillAllowed = null) =>
        Task.Run(() =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var result = Capture(target, size, deadline.Token, stillAllowed ?? (() => GameForeground.IsActive(target.Window)));
                deadline.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
            {
                throw new InvalidOperationException("等待游戏窗口画面超时，请保持游戏画面可见后重试。", ex);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070005))
            {
                throw new InvalidOperationException("系统拒绝了游戏窗口捕获权限，请使用手动标定。", ex);
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException($"系统无法捕获游戏窗口（0x{ex.HResult:X8}），请使用手动标定。", ex);
            }
        }, token);

    private static RgbaSquare Capture(GameMapCapture.Target target, int size, CancellationToken token, Func<bool> stillAllowed)
    {
        void RequireTarget()
        {
            token.ThrowIfCancellationRequested();
            if (!stillAllowed()) throw new InvalidOperationException("请保持原神在前台，等待窗口取样完成。");
        }

        token.ThrowIfCancellationRequested();
        if (!GraphicsCaptureSession.IsSupported())
            throw new InvalidOperationException("此系统不支持 Windows 窗口捕获，请使用手动标定。");

        var bounds = Bounds(target);
        RequireTarget();
        var item = CreateItem(target.Window);
        var extent = item.Size;
        var crop = ClientCrop(bounds, target.Client, new Size(extent.Width, extent.Height), size);
        // D3D_DRIVER_TYPE_HARDWARE, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_SDK_VERSION.
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7, out var device, out _, out var context));
        try
        {
            using var direct3D = WrapDevice(device);
            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(direct3D,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, extent);
            using var session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            // The callback only signals. Cancellation and disposal cannot race a callback reading a frame.
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pool.FrameArrived += (_, _) => arrived.TrySetResult();
            if (Bounds(target) != bounds) throw new InvalidOperationException(Changed);
            RequireTarget();
            session.StartCapture();
            arrived.Task.Wait(token);
            token.ThrowIfCancellationRequested();
            using var frame = pool.TryGetNextFrame() ?? throw new InvalidOperationException("系统未返回游戏窗口画面。");
            RequireTarget();
            if (frame.ContentSize.Width != extent.Width || frame.ContentSize.Height != extent.Height ||
                Bounds(target) != bounds)
                throw new InvalidOperationException(Changed);
            using var surface = frame.Surface;
            var pixels = ReadCrop(device, context, surface, crop, token);
            RequireTarget();
            if (Bounds(target) != bounds) throw new InvalidOperationException(Changed);
            GameMapCapture.ConvertBgrx(pixels);
            return new(pixels, size);
        }
        finally
        {
            Marshal.Release(context);
            Marshal.Release(device);
        }
    }

    internal static Rectangle Bounds(GameMapCapture.Target target)
    {
        const int extendedFrameBounds = 9;
        var origin = new Point();
        if (target.Window == 0 || GetWindowThreadProcessId(target.Window, out var pid) == 0 ||
            pid == 0 || pid != target.Process || !GetClientRect(target.Window, out var client) ||
            !ClientToScreen(target.Window, ref origin) ||
            new Rectangle(origin.X, origin.Y, client.Right, client.Bottom) != target.Client ||
            DwmGetWindowAttribute(target.Window, extendedFrameBounds, out var frame, Marshal.SizeOf<Rect>()) != 0)
            throw new InvalidOperationException(Changed);
        return Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
    }

    // Physical DWM bounds exclude invisible resize margins. Never estimate a title-bar height from DPI.
    internal static Rectangle ClientCrop(Rectangle bounds, Rectangle client, Size content, int size)
    {
        var area = new Rectangle(client.X, client.Y, size, size);
        if (size is <= 0 or > 4096 || !client.Contains(area) || !bounds.Contains(area) || bounds.Size != content)
            throw new InvalidOperationException(Mismatch);
        area.Offset(-bounds.Left, -bounds.Top);
        return area;
    }

    internal static GraphicsCaptureItem CreateItem(nint window)
    {
        using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem",
            new Guid("3628e81b-3cac-4c60-b7f4-23ce0e0c3356")); // IGraphicsCaptureItemInterop
        var iid = new Guid("79c3f95b-31f7-4ec2-a464-632ef5d30760");
        Marshal.ThrowExceptionForHR(Method<CreateForWindow>(factory.ThisPtr, 3)(factory.ThisPtr, window, in iid, out var item));
        try { return GraphicsCaptureItem.FromAbi(item); }
        finally { Marshal.Release(item); }
    }

    internal static IDirect3DDevice WrapDevice(nint device)
    {
        var iid = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"); // IDXGIDevice
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, in iid, out var dxgi));
        try
        {
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var wrapped));
            try { return MarshalInterface<IDirect3DDevice>.FromAbi(wrapped); }
            finally { Marshal.Release(wrapped); }
        }
        finally { Marshal.Release(dxgi); }
    }

    internal static byte[] ReadCrop(nint device, nint context, IDirect3DSurface surface, Rectangle crop, CancellationToken token)
    {
        using var access = ((IWinRTObject)surface).NativeObject.As(
            new Guid("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1")); // IDirect3DDxgiInterfaceAccess
        var iid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"); // ID3D11Texture2D
        Marshal.ThrowExceptionForHR(Method<GetInterface>(access.ThisPtr, 3)(access.ThisPtr, in iid, out var texture));
        nint staging = 0;
        try
        {
            Method<GetDesc>(texture, 10)(texture, out var source);
            if (source.Format != (int)DirectXPixelFormat.B8G8R8A8UIntNormalized || source.SampleCount != 1 ||
                crop.Left < 0 || crop.Top < 0 || crop.Right > source.Width || crop.Bottom > source.Height)
                throw new InvalidOperationException(Mismatch);
            // Only this square goes into CPU-readable memory. The window surface stays on the GPU.
            var desc = new TextureDesc
            {
                Width = crop.Width, Height = crop.Height, MipLevels = 1, ArraySize = 1, Format = source.Format,
                SampleCount = 1, Usage = 3, CpuAccessFlags = 0x20000 // D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ
            };
            Marshal.ThrowExceptionForHR(Method<CreateTexture2D>(device, 5)(device, in desc, 0, out staging));
            var box = new Box { Left = crop.Left, Top = crop.Top, Right = crop.Right, Bottom = crop.Bottom, Back = 1 };
            token.ThrowIfCancellationRequested();
            Method<CopySubresourceRegion>(context, 46)(context, staging, 0, 0, 0, 0, texture, 0, in box);
            Method<Flush>(context, 111)(context);
            var map = Method<Map>(context, 14);
            var unmap = Method<Unmap>(context, 15);
            Mapped data;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int hr = map(context, staging, 0, 1, 0x100000, out data); // READ, DO_NOT_WAIT
                if (hr != unchecked((int)0x887A000A)) // DXGI_ERROR_WAS_STILL_DRAWING
                {
                    Marshal.ThrowExceptionForHR(hr);
                    break;
                }
                token.WaitHandle.WaitOne(4);
            }
            try
            {
                int rowBytes = 4 * crop.Width;
                if (data.Pointer == 0 || data.RowPitch < rowBytes) throw new InvalidOperationException(Mismatch);
                var bytes = new byte[rowBytes * crop.Height];
                for (int y = 0; y < crop.Height; y++)
                    Marshal.Copy(data.Pointer + checked(y * data.RowPitch), bytes, y * rowBytes, rowBytes);
                return bytes;
            }
            finally { unmap(context, staging, 0); }
        }
        finally
        {
            if (staging != 0) Marshal.Release(staging);
            Marshal.Release(texture);
        }
    }

    // Only the x64 Windows SDK methods needed above, in d3d11.h COM vtable order including inherited slots.
    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Front, Right, Bottom, Back; }
    [StructLayout(LayoutKind.Sequential)] private struct Mapped { public nint Pointer; public int RowPitch, DepthPitch; }
    [StructLayout(LayoutKind.Sequential)] private struct TextureDesc
    {
        public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    private delegate int CreateForWindow(nint factory, nint window, in Guid iid, out nint item);
    private delegate int GetInterface(nint access, in Guid iid, out nint texture);
    private delegate void GetDesc(nint texture, out TextureDesc desc);
    private delegate int CreateTexture2D(nint device, in TextureDesc desc, nint initialData, out nint texture);
    private delegate void CopySubresourceRegion(nint context, nint dest, int destIndex, int x, int y, int z,
        nint source, int sourceIndex, in Box box);
    private delegate int Map(nint context, nint resource, int index, int type, int flags, out Mapped data);
    private delegate void Unmap(nint context, nint resource, int index);
    private delegate void Flush(nint context);

    [DllImport("d3d11")] internal static extern int D3D11CreateDevice(nint adapter, int driver, nint software,
        int flags, nint levels, int count, int sdk, out nint device, out int featureLevel, out nint context);
    [DllImport("d3d11")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint device);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out Rect client);
    [DllImport("user32")] private static extern bool ClientToScreen(nint window, ref Point origin);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out Rect frame, int size);
}
