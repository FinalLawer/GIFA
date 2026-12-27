using System.Diagnostics;

namespace Gifa.Core;

// Arm only while the player is visible. Unknown results never count as an exit.
internal sealed class GameExit
{
    private bool armed;
    private int misses;

    internal void Reset() { armed = false; misses = 0; }
    internal bool Observe(bool? running)
    {
        if (running != false)
        {
            if (running == true) armed = true;
            misses = 0;
            return false;
        }
        if (!armed || ++misses < 2) return false;
        Reset();
        return true;
    }

    internal static bool? Running()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            int session = self.SessionId;
            foreach (var name in new[] { "YuanShen", "GenshinImpact" })
            {
                var processes = Process.GetProcessesByName(name);
                try
                {
                    if (processes.Any(p => p.SessionId == session)) return true;
                }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            return false;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        { return null; }
    }
}
