using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Gifa.Input;

internal static class GameForeground
{
    private const uint QueryLimitedInformation = 0x1000;
    [ThreadStatic] private static char[]? imagePath;

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
        [Out] char[] path, ref uint length);

    internal static bool IsGameImage(ReadOnlySpan<char> path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("YuanShen.exe", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("GenshinImpact.exe", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsActive() => IsActive(GetForegroundWindow());

    internal static bool AllowsPress(bool gameActive, PlayerAction action, Func<PlayerAction, bool>? canRecover) =>
        gameActive || (action is PlayerAction.ToggleVisible or PlayerAction.TogglePassThrough or PlayerAction.ToggleImmersion
            && canRecover?.Invoke(action) == true);

    internal static bool IsActive(nint window)
    {
        if (window == 0 || window != GetForegroundWindow() ||
            GetWindowThreadProcessId(window, out var pid) == 0 || pid == 0) return false;
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid) return false;
        var buffer = imagePath ??= new char[32768];
        var length = (uint)buffer.Length;
        return QueryFullProcessImageNameW(process, 0, buffer, ref length) &&
            IsGameImage(buffer.AsSpan(0, (int)length)) && window == GetForegroundWindow();
    }
}
