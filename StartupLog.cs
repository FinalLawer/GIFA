using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Gifa;

internal static class StartupLog
{
    private static string? path;

    internal static void Start()
    {
        try
        {
            var log = Path.Combine(Path.GetTempPath(), "GIFA-startup.log");
            var version = typeof(StartupLog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            File.WriteAllText(log, $"{DateTimeOffset.Now:O} GIFA {version}, Windows {Environment.OSVersion.Version} " +
                $"({RuntimeInformation.OSArchitecture}, process {RuntimeInformation.ProcessArchitecture}){Environment.NewLine}");
            path = log;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
    }

    internal static void Write(string stage, Exception? error = null)
    {
        if (path is not { } log) return;
        try
        {
            File.AppendAllText(log, $"{DateTimeOffset.Now:O} {stage}{Environment.NewLine}" +
                (error is null ? "" : error + Environment.NewLine));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void ShowFailure(string stage, Exception error)
    {
        Write(stage, error);
        var location = path is { } log ? $"\r\n\r\n启动日志\r\n{log}" : "";
        MessageBoxW(IntPtr.Zero, $"{stage}\r\n\r\n{error.Message}{location}", "GIFA 启动失败", 0x10);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
