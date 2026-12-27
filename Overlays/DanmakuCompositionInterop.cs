using System.Numerics;
using System.Runtime.InteropServices;

namespace Gifa.Overlays;

internal sealed partial class DanmakuCompositionWindow
{
    // Slots are in Windows SDK ABI order (including the skipped methods/overloads).
    [ComImport, Guid("5f4633fe-1e08-4cb8-8c75-ce24333f5602"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositionDesktopDevice
    {
        [PreserveSig] int Commit();
        void _VtblGap1_2();
        [PreserveSig] int CreateVisual(out ICompositionVisual visual);
        void _VtblGap2_1();
        [PreserveSig] int CreateSurface(uint width, uint height, int format, int alphaMode, out ICompositionSurface surface);
        void _VtblGap3_12();
        [PreserveSig] int CreateEffectGroup(out ICompositionEffectGroup effect);
        void _VtblGap4_1();
        [PreserveSig] int CreateAnimation(out ICompositionAnimation animation);
        [PreserveSig] int CreateTargetForHwnd(IntPtr hwnd, int topmost, out ICompositionTarget target);
    }

    [ComImport, Guid("eacdd04c-117e-4e17-88f4-d1b12b0e3d89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositionTarget
    {
        [PreserveSig] int SetRoot(ICompositionVisual visual);
    }

    [ComImport, Guid("4d93059d-097b-4651-9a60-f0f25116e2f3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositionVisual
    {
        [PreserveSig] int SetOffsetXAnimation(ICompositionAnimation animation);
        [PreserveSig] int SetOffsetX(float offset);
        void _VtblGap1_3();
        [PreserveSig] int SetTransform(in Matrix3x2 matrix);
        void _VtblGap2_1();
        [PreserveSig] int SetEffect(ICompositionEffectGroup effect);
        [PreserveSig] int SetBitmapInterpolationMode(int mode);
        void _VtblGap3_2();
        [PreserveSig] int SetClip(in RectF clip);
        [PreserveSig] int SetContent(ICompositionSurface surface);
        [PreserveSig] int AddVisual(ICompositionVisual visual, int insertAbove, IntPtr reference);
        [PreserveSig] int RemoveVisual(ICompositionVisual visual);
        [PreserveSig] int RemoveAllVisuals();
    }

    [ComImport, Guid("a7929a74-e6b2-4bd6-8b95-4040119ca34d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositionEffectGroup
    {
        void _VtblGap1_1();
        [PreserveSig] int SetOpacity(float opacity);
    }

    [ComImport, Guid("cbfd91d9-51b2-45e4-b3de-d19ccfb863c5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositionAnimation
    {
        void _VtblGap1_1();
        [PreserveSig] int SetAbsoluteBeginTime(long start);
        [PreserveSig] int AddCubic(double start, float constant, float linear, float quadratic, float cubic);
        void _VtblGap2_2();
        [PreserveSig] int End(double end, float finalValue);
    }

    [ComImport, Guid("bb8a4953-2c99-4f5a-96f5-4819027fa3ac"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositionSurface
    {
        [PreserveSig] int BeginDraw(IntPtr updateRect, in Guid iid, out ID2dRenderTarget context, out PointI offset);
        [PreserveSig] int EndDraw();
    }

    [ComImport, Guid("2cd90694-12e2-11dc-9fed-001143a055f9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID2dRenderTarget
    {
        void _VtblGap1_1();
        [PreserveSig] int CreateBitmap(SizeU size, IntPtr data, uint stride, in BitmapProperties properties, out IntPtr bitmap);
        void _VtblGap2_21();
        [PreserveSig] void DrawBitmap(IntPtr bitmap, in RectF destination, float opacity, int interpolation, IntPtr source);
        void _VtblGap3_20();
        [PreserveSig] void Clear(IntPtr color);
        void _VtblGap4_3();
        [PreserveSig] void SetDpi(float x, float y);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointI { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct RectF(float left, float top, float right, float bottom)
    {
        public readonly float Left = left, Top = top, Right = right, Bottom = bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct SizeU(uint width, uint height)
    {
        public readonly uint Width = width, Height = height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct BitmapProperties(int format, int alphaMode, float dpiX, float dpiY)
    {
        public readonly int Format = format, AlphaMode = alphaMode;
        public readonly float DpiX = dpiX, DpiY = dpiY;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint Style;
        public WindowProcedure Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
    }

    [DllImport("d3d11", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, int flags,
        IntPtr featureLevels, uint levelCount, int sdkVersion, out IntPtr device, IntPtr featureLevel, IntPtr context);

    [DllImport("d2d1", ExactSpelling = true)]
    private static extern int D2D1CreateDevice(IntPtr dxgi, IntPtr options, out IntPtr device);

    [DllImport("dcomp", ExactSpelling = true)]
    private static extern int DCompositionCreateDevice2(IntPtr renderingDevice, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out ICompositionDesktopDevice composition);

    [DllImport("kernel32", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32", EntryPoint = "RegisterClassW", ExactSpelling = true, SetLastError = true)]
    private static extern ushort RegisterClass(ref WndClass definition);

    [DllImport("user32", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int styles, IntPtr atom, string title, int style, int left, int top,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameters);

    [DllImport("user32", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr window, uint colorKey, byte alpha, uint flags);

    [DllImport("user32", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32", EntryPoint = "DefWindowProcW", ExactSpelling = true)]
    private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
