using System.IO;
using System.Runtime.CompilerServices;

namespace Gifa;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        StartupLog.Start();
        try
        {
            // WPF builds its font directory URI from windir. Restore it before WPF initializes.
            var windows = Path.GetDirectoryName(Environment.SystemDirectory);
            if (windows is not null && !string.Equals(Environment.GetEnvironmentVariable("windir"), windows, StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable("windir", windows, EnvironmentVariableTarget.Process);
            StartupLog.Write("初始化 Windows 界面");
            return RunApplication();
        }
        catch (Exception error)
        {
            StartupLog.ShowFailure("Windows 界面异常", error);
            return 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApplication()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
