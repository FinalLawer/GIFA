using System.Runtime.InteropServices;

namespace Gifa.Input;

internal static class ShortcutNative
{
    public const int WmHotkey = 0x0312, WmPowerBroadcast = 0x0218, WmWtsSessionChange = 0x02B1;
    public const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
    public const int WmRightDown = 0x0204, WmRightUp = 0x0205, WmXDown = 0x020B, WmXUp = 0x020C;
    public const int WtsConsoleConnect = 1, WtsConsoleDisconnect = 2, WtsRemoteConnect = 3,
        WtsRemoteDisconnect = 4, WtsSessionLock = 7, WtsSessionUnlock = 8;
    public const int PbtSuspend = 4, PbtResumeSuspend = 7, PbtResumeAutomatic = 18;
    public const uint ModNoRepeat = 0x4000;
    public const int WhKeyboardLl = 13, WhMouseLl = 14;
    public const uint KeyboardExtended = 0x01, KeyboardInjected = 0x10, MouseInjected = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardEvent
    {
        public uint VirtualKey, ScanCode, Flags, Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseEvent
    {
        public int PointX, PointY;
        public uint Data, Flags, Time;
        public nuint ExtraInfo;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint LowLevelHook(int code, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterHotKey(nint hwnd, int id);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern nint SetWindowsHookExW(int id, LowLevelHook hook, nint module, uint threadId);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern nint GetModuleHandleW(string? moduleName);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WTSUnRegisterSessionNotification(nint hwnd);

    internal static bool IsDown(uint virtualKey) => (GetAsyncKeyState((int)virtualKey) & 0x8000) != 0;
}
