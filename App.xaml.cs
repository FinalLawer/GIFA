using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Gifa.Core;

namespace Gifa;

public partial class App : Application
{
    private DesktopSession? session;
    private Mutex? instance;
    private bool ownsInstance;

    protected override async void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);
        if (args.Args.SequenceEqual(new[] { "--test-target" }))
        {
            var target = new Window { Title = "GIFA 桌面输入测试", Width = 420, Height = 320, ShowActivated = false,
                Content = new System.Windows.Controls.Button { Content = "穿透命中测试背景窗口" } };
            target.Closed += (_, _) => Shutdown();
            target.Show();
            return;
        }
        var dualProbe = ReadArg(args.Args, "--verify-dual");
        var lanProbe = ReadArg(args.Args, "--verify-lan");
        string? report = lanProbe ?? dualProbe ?? ReadArg(args.Args, "--verify");
        try
        {
            var folder = EnsureDirectory(report is null ? ReadArg(args.Args, "--data-dir") : null, report is not null);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToUpperInvariant())))[..20];
            instance = new Mutex(false, "Local\\GifaCSharp-" + key);
            try { ownsInstance = instance.WaitOne(args.Args.Contains("--elevated") ? 5000 : 0); }
            catch (AbandonedMutexException) { ownsInstance = true; }
            if (!ownsInstance) { if (report is null) MessageBox.Show("GIFA 已使用这套配置运行。", "GIFA"); Shutdown(1); return; }
            session = new DesktopSession(this, folder, verification: report is not null);
            session.ShowLauncher();
            if (report is not null)
            {
                if (lanProbe != null) await LanProbe.RunAsync(this, session, report);
                else if (dualProbe != null) await DesktopProbe.RunDualAsync(session, report);
                else await DesktopProbe.RunAsync(session, report);
                session.Exit();
                return;
            }
            session.RestoreLan();
            if (session.Settings.LanRole == "client") return;
            if (ReadArg(args.Args, "--open") is { } video) await session.TryAsync(() => session.AddAsync(video, true));
            else if (session.Settings.ResumeOnLaunch && BiliAddress.NormalizeId(session.Settings.LastVideoId) is { } last)
                await session.TryAsync(() => session.PlayAsync(new BiliVideo(last, Math.Max(1, session.Settings.LastPart))));
        }
        catch (Exception error)
        {
            if (report is null) MessageBox.Show(error.Message, "GIFA 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            else if (!File.Exists(report)) await File.WriteAllTextAsync(report, System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = error.ToString() }));
            if (session is null) Shutdown(1);
            else session.Exit(1);
        }
    }

    private static string? ReadArg(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);
        return index >= 0 && index < args.Length - 1 ? args[index + 1] : null;
    }

    private static string EnsureDirectory(string? path, bool verify)
    {
        var fallback = Path.Combine(AppContext.BaseDirectory, "data");
        if (path is not null) return ClaimDirectory(path);
        if (verify) return ClaimDirectory(Path.Combine(Path.GetTempPath(), "gifa-csharp-smoke-" + Guid.NewGuid().ToString("N")));
        try { return ClaimDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GIFA-CSharp")); }
        catch (UnauthorizedAccessException) { return ClaimDirectory(fallback); }
    }

    private static string ClaimDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(full);
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new IOException("配置目录不能是链接。");
        var marker = Path.Combine(full, ".gifa-csharp-data");
        if (!File.Exists(marker))
        {
            if (Directory.EnumerateFileSystemEntries(full).Any()) throw new IOException("这个目录已经有内容。请选择独立的空配置目录，不要使用旧版的 data。");
            using var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        return full;
    }

    protected override void OnExit(ExitEventArgs args)
    {
        try { session?.Dispose(); }
        finally
        {
            if (ownsInstance) instance?.ReleaseMutex();
            instance?.Dispose();
        }
        base.OnExit(args);
    }
}
