using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Gifa.Core;
using Gifa.Input;

namespace Gifa;

internal static class DesktopProbe
{
    internal static async Task RunAsync(DesktopSession session, string report)
    {
        var sampleVideo = new BiliVideo("BV1KZ4y1Z7tJ", 1);
        session.Settings.Volume = 0;
        session.Settings.Muted = true;
        session.Settings.ResumeOnLaunch = false;
        await session.PlayAsync(sampleVideo);
        var player = session.Player ?? throw new InvalidOperationException("失去播放器");
        try
        {
            await WaitAsync(() => player.Current is { Position: > 1, Playing: true, Ready: >= 2, Width: > 0, Frames: > 0 },
                () => "B 站公开样本未开始播放：" + session.StatusText, 32);
        }
        catch (TimeoutException error)
        {
            var page = player.Core is { } browser ? await browser.ExecuteScriptAsync("""
                (() => ({ title: document.title, href: location.origin + location.pathname,
                    visibility: document.visibilityState, bridge: typeof window.__gifaPlayback,
                    videos: [...document.querySelectorAll('video')].slice(0, 4).map(video => ({ ready: video.readyState,
                        network: video.networkState, paused: video.paused, position: video.currentTime, error: video.error?.code })) }))()
                """) : "null";
            throw new TimeoutException(error.Message + "；页面状态 " + page, error);
        }
        await VerifyOriginalPageAsync(player);
        session.Settings.LeanPage = true;
        await player.ApplyPageRenderingAsync();
        await VerifyOriginalPageAsync(player);
        session.Settings.LeanPage = false;
        await player.ApplyPageRenderingAsync();
        await VerifyMaximizeRestoreAsync(player);
        var first = player.Current!;
        const double preferredRate = 1.5;
        session.Settings.Rate = preferredRate;
        await session.ApplyPlaybackSettingsAsync();
        await WaitAsync(() => player.Current is { Rate: preferredRate }, () => "常规倍速未生效", 5);
        await session.RunActionAsync(PlayerAction.TogglePlay);
        await WaitAsync(() => player.Current?.Playing == false, () => "暂停未生效", 5);
        await player.CommandAsync("seek", 15);
        await WaitAsync(() => player.Current is { Position: >= 14, Position: <= 16, Seeking: false }, () => "拖动进度未生效", 8);
        await session.RunActionAsync(PlayerAction.TogglePlay);
        await WaitAsync(() => player.Current is { Position: > 16, Playing: true }, () => "继续播放未生效", 8);
        await VerifyDesktopInputAsync(player);
        await session.LoginAsync();
        var login = session.LoginBrowser ?? throw new InvalidOperationException("登录窗未创建");
        var loginReady = Stopwatch.StartNew();
        while (loginReady.Elapsed < TimeSpan.FromSeconds(24) &&
            await login.ExecuteScriptAsync("!!document.querySelector('.login__main, .login-scan__qrcode')") != "true") await Task.Delay(250);
        if (loginReady.Elapsed >= TimeSpan.FromSeconds(24) || login.Profile.ProfileName != player.Core?.Profile.ProfileName)
            throw new InvalidOperationException("未取得官方登录表单或登录、播放器未共享独立配置。");
        session.CloseLogin();
        await player.ToggleImmersionAsync();
        var immersion = player.Immersive;
        if (immersion) await player.ToggleImmersionAsync();
        var title = GuideQueue.Find(session.Settings, sampleVideo.Id)?.Title;
        session.StopPlayer();
        var persisted = new SettingsStore(session.DataDirectory).Load();
        var entry = GuideQueue.Find(persisted, sampleVideo.Id);
        if (entry is not { Position: > 13 }) throw new InvalidOperationException("观看进度未保存");
        if (persisted.Rate != preferredRate) throw new InvalidOperationException("常规倍速未保存");
        await session.PlayAsync(sampleVideo);
        var resumedPlayer = session.Player ?? throw new InvalidOperationException("失去续播播放器");
        await WaitAsync(() => resumedPlayer.Current is { Playing: true } state && state.Position >= entry.Position - .85,
            () => $"闭窗后未续播。目标 {entry.Position:0.00}，URL {resumedPlayer.Url}，状态 {resumedPlayer.Current}；{session.StatusText}", 35);
        var resumed = resumedPlayer.Current!.Position;
        await WaitAsync(() => resumedPlayer.Current is { Playing: true, Seeking: false, Rate: preferredRate } state && state.Position >= resumed + 1,
            () => $"进度已恢复，但未按保存倍速继续播放：{resumedPlayer.Current}", 8);
        var continued = resumedPlayer.Current!.Position;
        var second = new BiliVideo(sampleVideo.Id, 2);
        await session.PlayAsync(second);
        await WaitAsync(() => resumedPlayer.Video == second && resumedPlayer.Current is { Playing: true, Position: > 0.5, Ready: >= 2, Frames: > 0, Rate: preferredRate },
            () => $"第二分 P 未按常规倍速播放：{resumedPlayer.Current}；{session.StatusText}", 28);
        await session.RunActionAsync(PlayerAction.HoldRate);
        await WaitAsync(() => resumedPlayer.Current?.Rate == session.Settings.HoldRate, () => "长按倍速未生效", 5);
        await session.RunActionAsync(PlayerAction.HoldRate, InputPhase.Released);
        await WaitAsync(() => resumedPlayer.Current is { Rate: preferredRate } && session.Settings.Rate == preferredRate,
            () => "松开未恢复保存的常规倍速", 5);
        await CheckJumpAsync(PlayerAction.SeekForward, 5);
        await CheckJumpAsync(PlayerAction.SeekBack, -5);
        var secondPart = resumedPlayer.Current!.Url;
        var sameWindow = session.Player;
        session.HideLauncher();
        await WaitAsync(() => !session.LauncherVisible && session.Player == sameWindow && sameWindow.Visible,
            () => "关闭启动器影响了播放窗口", 5);
        session.ShowLauncher();
        if (!session.LauncherVisible || session.Player != sameWindow) throw new InvalidOperationException("重建启动器失败");
        session.StopPlayer();
        using var output = new FileStream(report, FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(output, new
        {
            ok = true, video = first.Url, title, dimensions = new[] { first.Width, first.Height }, first.Frames,
            persisted = entry.Position, resumed, continued, secondPart, preferredRate, holdRateRestored = true, launcherReopened = true,
            relativeJumpsStayOnPart = true, desktopClickThrough = true, immersion, sharedLoginForm = true,
            originalRightAndParts = true, maximizeRestore = true, reportType = "public video smoke"
        }, new JsonSerializerOptions { WriteIndented = true });

        async Task CheckJumpAsync(PlayerAction action, double offset)
        {
            var start = resumedPlayer.Current?.Position ?? throw new InvalidOperationException("第二分 P 没有播放进度");
            var target = Math.Max(0, start + offset);
            var landed = false;
            void Observe(Playback.VideoSample sample, BiliVideo address)
            {
                if (address == second && sample.Kind == "seeked" && Math.Abs(sample.Position - target) < 1.6)
                    landed = true;
            }
            resumedPlayer.Sampled += Observe;
            try
            {
                await session.RunActionAsync(action);
                await WaitAsync(() => landed && resumedPlayer.Video == second,
                    () => $"跳转 {offset:+0;-0} 秒未落在第二分 P（{start:0.00} → {target:0.00}）：{resumedPlayer.Current}；{session.StatusText}", 8);
            }
            finally { resumedPlayer.Sampled -= Observe; }
        }
    }

    private static async Task VerifyMaximizeRestoreAsync(Playback.BrowserPlayer player)
    {
        if (IsZoomed(player.Handle)) throw new InvalidOperationException("验收开始时浮窗不应处于最大化状态");
        ShowWindow(player.Handle, 3);
        await WaitAsync(() => IsZoomed(player.Handle), () => "浮窗最大化未生效", 5);
        ShowWindow(player.Handle, 9);
        await WaitAsync(() => !IsZoomed(player.Handle), () => "浮窗最大化后未能还原", 5);
    }

    private static async Task VerifyOriginalPageAsync(Playback.BrowserPlayer player)
    {
        if (player.Core is not { } browser) throw new InvalidOperationException("播放器页面尚未创建");
        var visible = await browser.ExecuteScriptAsync("""
            (() => {
                const right = document.querySelector('.right-container,#reco_list');
                const parts = document.querySelector('.video-sections-container,.video-pod');
                const shown = element => !!element && getComputedStyle(element).display !== 'none' && element.getClientRects().length > 0;
                return shown(right) && shown(parts);
            })()
            """);
        if (visible != "true") throw new InvalidOperationException("B 站原右侧栏或分 P 列表仍被隐藏");
    }

    private static async Task VerifyDesktopInputAsync(Playback.BrowserPlayer player)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("找不到验收程序");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(DesktopProbe).Assembly.Location);
        start.ArgumentList.Add("--test-target");
        using var target = Process.Start(start) ?? throw new InvalidOperationException("未能创建命中测试目标");
        try
        {
            await WaitAsync(() => { target.Refresh(); return target.MainWindowHandle != IntPtr.Zero; }, () => "背景测试窗未响应", 8);
            var bounds = player.Bounds ?? throw new InvalidOperationException("无法取得浮窗几何范围");
            var point = new PixelPoint { X = (int)(bounds.X + bounds.Width / 2), Y = (int)(bounds.Y + bounds.Height / 2) };
            if (!SetWindowPos(target.MainWindowHandle, (IntPtr)(-1), point.X - 140, point.Y - 100, 280, 200, 0x10) ||
                !SetWindowPos(player.Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x13))
                throw new InvalidOperationException("无法摆放背景测试窗");
            await WaitAsync(() => At(point) == Environment.ProcessId, () => "常规模式没有命中置顶的视频窗口", 5);
            player.TogglePass();
            try
            {
                await WaitAsync(() => player.Passthrough && At(point) == target.Id,
                    () => $"穿透未命中背景测试进程（状态 {player.Passthrough}，命中 {At(point)}，预期 {target.Id}）", 5);
                var previous = player.Current?.Position ?? 0;
                await WaitAsync(() => player.Current?.Position > previous + .2, () => "穿透时媒体停止播放", 6);
            }
            finally { if (player.Passthrough) player.TogglePass(); }
            await WaitAsync(() => !player.Passthrough && At(point) == Environment.ProcessId, () => "未恢复正常命中", 5);
        }
        finally
        {
            if (!target.HasExited)
            {
                if (!target.CloseMainWindow() || !target.WaitForExit(2000)) target.Kill();
            }
        }
    }

    private static uint At(PixelPoint point)
    {
        var window = WindowFromPoint(point);
        var root = GetAncestor(window, 2);
        GetWindowThreadProcessId(root == IntPtr.Zero ? window : root, out var pid);
        return pid;
    }

    [StructLayout(LayoutKind.Sequential)] private struct PixelPoint { public int X, Y; }
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(PixelPoint point);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    internal static async Task WaitAsync(Func<bool> check, Func<string> error, int seconds)
    {
        var start = Stopwatch.StartNew();
        while (!check())
        {
            if (start.Elapsed > TimeSpan.FromSeconds(seconds)) throw new TimeoutException(error());
            await Task.Delay(160);
        }
    }
}
