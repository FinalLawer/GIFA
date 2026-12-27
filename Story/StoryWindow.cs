using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Gifa.Input;
using Forms = System.Windows.Forms;

namespace Gifa.Story;

internal readonly record struct StoryTarget(nint Handle, uint ProcessId, Rectangle Client);
internal readonly record struct StoryAction(StoryActionKind Kind, Point Position = default, StoryStep Next = StoryStep.Dialogue);
internal enum StoryActionKind { Advance, Choose, Interact, Back }
internal enum StoryStep { Dialogue, DailyReward, DailyRewardItems, ExpeditionCollect, ExpeditionRedispatch, ExpeditionExit }
internal enum StoryInputResult { Skipped, Sent, Blocked }

internal static class StoryWindow
{
    private const uint Space = 0x20, Escape = 0x1B, Interact = 0x46, LeftButton = 0x01;
    private const uint KeyInput = 1, KeyUp = 0x0002, ScanCode = 0x0008;
    private const uint MouseInputType = 0, MouseMove = 0x0001, LeftDown = 0x0002, LeftUp = 0x0004,
        VirtualDesktop = 0x4000, Absolute = 0x8000;
    private const long LayeredWindow = 0x00080000;
    private static readonly uint[] Modifiers = [0x10, 0x11, 0x12, 0x5B, 0x5C];
    private static readonly Input[] AdvanceInputs = [Key(0x39, ScanCode), Key(0x39, ScanCode | KeyUp)];
    private static readonly Input[] BackInputs = [Key(0x01, ScanCode), Key(0x01, ScanCode | KeyUp)];
    private static readonly Input[] InteractInputs = [Key(0x21, ScanCode), Key(0x21, ScanCode | KeyUp)];
    private static readonly Input ClickDown = Mouse(LeftDown);
    private static readonly Input ClickUp = Mouse(LeftUp);
    private static readonly int InputSize = Marshal.SizeOf<Input>();

    private static Input Key(ushort scan, uint flags) => new()
    {
        Type = KeyInput,
        Data = new() { Keyboard = new() { Scan = scan, Flags = flags } }
    };

    private static Input Mouse(uint flags, int x = 0, int y = 0) => new()
    {
        Type = MouseInputType,
        Data = new() { Mouse = new() { X = x, Y = y, Flags = flags } }
    };

    internal static StoryTarget? ForegroundGame()
    {
        var handle = GetForegroundWindow();
        if (handle == 0) return null;
        var windowClass = new StringBuilder(64);
        if (GetClassNameW(handle, windowClass, windowClass.Capacity) == 0 ||
            !string.Equals(windowClass.ToString(), "UnityWndClass", StringComparison.Ordinal))
            return null;

        GetWindowThreadProcessId(handle, out var processId);
        if (!IsGameProcess(processId) ||
            !GetClientRect(handle, out var rect) ||
            !ClientToScreen(handle, out var origin))
            return null;

        var client = new Rectangle(origin.X, origin.Y, rect.Right - rect.Left, rect.Bottom - rect.Top);
        // At smaller sizes the dialogue option marks lose too much detail.
        if (client.Width < 960 || client.Height < 540 || !Forms.SystemInformation.VirtualScreen.Contains(client))
            return null;
        return new(handle, processId, client);
    }

    private static bool IsGameProcess(uint processId)
    {
        if (processId == 0) return false;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName.Equals("YuanShen", StringComparison.OrdinalIgnoreCase) ||
                process.ProcessName.Equals("GenshinImpact", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return false; }
    }

    internal static bool OwnsPoint(StoryTarget target, Point point)
    {
        var hit = WindowFromPoint(new() { X = point.X, Y = point.Y });
        return hit != 0 && GetAncestor(hit, 2) == target.Handle;
    }

    internal static bool HasClearView(StoryTarget target, Rectangle area)
    {
        var above = target.Handle;
        for (var count = 0; count < 128; count++)
        {
            above = GetWindow(above, 3); // GW_HWNDPREV
            if (above == 0) return true;
            if (!IsWindowVisible(above) || IsIconic(above)) continue;
            // CopyFromScreen with SRCCOPY leaves layered overlays out of the capture.
            if ((GetWindowLongPtrW(above, -20).ToInt64() & LayeredWindow) != 0) continue;
            if (DwmGetWindowAttribute(above, 14, out var cloaked, sizeof(uint)) == 0 && cloaked != 0) continue;
            if (GetWindowRect(above, out var rect) &&
                area.IntersectsWith(Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom)))
                return false;
        }
        return false;
    }

    internal static StoryInputResult Execute(StoryTarget target, StoryAction action)
    {
        if (Modifiers.Any(ShortcutNative.IsDown) || GetForegroundWindow() != target.Handle)
            return StoryInputResult.Skipped;
        GetWindowThreadProcessId(target.Handle, out var processId);
        if (processId != target.ProcessId) return StoryInputResult.Skipped;

        return action.Kind switch
        {
            StoryActionKind.Advance when !ShortcutNative.IsDown(Space) => Send(AdvanceInputs),
            StoryActionKind.Interact when !ShortcutNative.IsDown(Interact) => Send(InteractInputs),
            StoryActionKind.Back when !ShortcutNative.IsDown(Escape) => Send(BackInputs),
            StoryActionKind.Choose => ClickChoice(target, action.Position),
            _ => StoryInputResult.Skipped
        };
    }

    private static StoryInputResult ClickChoice(StoryTarget target, Point position)
    {
        if (ShortcutNative.IsDown(LeftButton) || !target.Client.Contains(position) || !OwnsPoint(target, position))
            return StoryInputResult.Skipped;

        var desktop = Forms.SystemInformation.VirtualScreen;
        // SendInput addresses the center of a pixel in the virtual desktop, including monitors left of the primary.
        var x = (int)(((position.X - desktop.Left) * 65536L + 32768) / desktop.Width);
        var y = (int)(((position.Y - desktop.Top) * 65536L + 32768) / desktop.Height);
        return Send([Mouse(MouseMove | VirtualDesktop | Absolute, x, y), ClickDown, ClickUp]);
    }

    private static StoryInputResult Send(Input[] inputs)
    {
        var count = (uint)inputs.Length;
        var inserted = SendInput(count, inputs, InputSize);
        if (inserted == count) return StoryInputResult.Sent;
        if (inserted == count - 1) SendInput(1, [inputs[^1]], InputSize);
        return StoryInputResult.Blocked;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { internal int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        internal uint Type;
        internal InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] internal KeyboardInput Keyboard;
        [FieldOffset(0)] internal MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        internal ushort VirtualKey, Scan;
        internal uint Flags, Time;
        internal nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        internal int X, Y;
        internal uint Data, Flags, Time;
        internal nuint ExtraInfo;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint window, StringBuilder name, int capacity);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out NativeRect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, out NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint window, int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint window, uint attribute, out uint value, uint size);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);
}
