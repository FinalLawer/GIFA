using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Gifa.Core;
using Gifa.Input;

namespace Gifa;

internal static class DesktopProbe
{
    internal static async Task RunDualAsync(DesktopSession session, string report)
    {
        session.Settings.EnableBearing = session.Settings.EnableViewBearing = true;
        session.BearingTools!.OptionsChanged();
        session.Settings.HideOnGameExit = true;
        session.Settings.Volume = 0;
        session.Settings.Muted = true;
        session.Settings.ResumeOnLaunch = false;
        var target = session.Layout.Video?.Bounds ?? new System.Drawing.Rectangle(36, 36, 800, 450);
        await session.PlayAsync(new BiliVideo("BV1KZ4y1Z7tJ", 1));
        var player = session.Player ?? throw new InvalidOperationException("没有播放器");
        await WaitAsync(() => player.Current is { Position: > 1, Playing: true, Ready: >= 2, Frames: > 0 },
            () => "公开测试视频未开始播放。" + session.StatusText, 34);
        var original = player.Bounds;
        await player.SetDualScreenAsync(target);
        if (!player.DualScreen || player.Passthrough || !player.Visible)
            throw new InvalidOperationException("全屏未就绪。" + session.StatusText);
        // Two pending script completions must not prevent synchronous native recovery.
        var oldLayout = player.SetDualScreenAsync(target);
        var unplug = player.SetDualScreenAsync(null);
        if (player.DualScreen || player.Bounds != original)
            throw new InvalidOperationException("等待网页期间无法恢复窗口。");
        var reconnect = player.SetDualScreenAsync(target);
        await Task.WhenAll(oldLayout, unplug, reconnect);
        if (!player.DualScreen) throw new InvalidOperationException("旧请求覆盖了新布局。");
        var geometry = await player.Core!.ExecuteScriptAsync("""
            (() => {
                const el = document.querySelector('video[data-gifa-video]');
                if (!el) return false;
                const rect = el.getBoundingClientRect();
                return Math.abs(rect.width - innerWidth) <= 2 && Math.abs(rect.height - innerHeight) <= 2
                    && getComputedStyle(el).objectFit === 'contain';
            })()
            """);
        if (geometry != "true") throw new InvalidOperationException("全屏比例错误。");
        var frame = await player.CommandAsync("frame", new { x = .1, y = .1, width = .1, height = .1, edge = 96 });
        if (Bearing.BearingFrame.Decode(frame) is null) throw new InvalidOperationException("全屏画面不可取样。");
        await session.RunActionAsync(PlayerAction.TogglePlay);
        await WaitAsync(() => player.Current?.Playing == false, () => "暂停未生效", 5);
        var at = player.Current!.Position;
        session.Settings.ForwardSeconds = 10;
        await session.RunActionAsync(PlayerAction.SeekForward);
        await WaitAsync(() => player.Current is { Seeking: false } state && Math.Abs(state.Position - at - 10) < 1, () => "快进未生效", 8);
        session.Settings.BackSeconds = 3;
        await session.RunActionAsync(PlayerAction.SeekBack);
        await WaitAsync(() => player.Current is { Seeking: false } state && Math.Abs(state.Position - at - 7) < 1, () => "后退未生效", 8);
        await session.RunActionAsync(PlayerAction.TogglePlay);
        await WaitAsync(() => player.Current?.Playing == true, () => "播放未恢复", 5);
        var rate = session.Settings.Rate;
        await session.RunActionAsync(PlayerAction.HoldRate);
        await session.RunActionAsync(PlayerAction.HoldRate, InputPhase.Released);
        await WaitAsync(() => player.Current!.Position > at + 7.5 && Math.Abs(player.Current.Rate - rate) < .01,
            () => "松开后速度未恢复", 5);
        await player.SetDualScreenAsync(null);
        if (player.DualScreen || player.Bounds != original || Math.Abs(session.Settings.Rate - rate) > .01)
            throw new InvalidOperationException("浮窗或常规倍速未恢复。");
        await player.CommandAsync("seek", 20);
        await WaitAsync(() => player.Current is { Seeking: false, Playing: true, Position: >= 19 and < 24 }, () => "样本定位失败", 8);
        await Task.Delay(500);
        var layer = session.BearingTools ?? throw new InvalidOperationException("无标定组件");
        var live = await layer.FindVideoMapAsync();
        if (live == null || live.Votes < 2 || live.Roi.CenterX is < .13 or > .16 || live.Roi.CenterY is < .22 or > .27)
            throw new InvalidOperationException($"多帧定位失败 {live?.Roi}");
        await player.CommandAsync("pause");
        await WaitAsync(() => player.Current?.Playing == false, () => "暂停失败", 5);
        var paused = await layer.FindVideoMapAsync();
        if (paused == null || paused.Votes != 1 || layer.StillCurrent(live))
            throw new InvalidOperationException("暂停标定或旧提案失效检查失败");
        var firstCrop = await layer.GuideMapAsync(player,player.Current!,default);
        if (firstCrop?.Patch == null)
            throw new InvalidOperationException($"影月月跟跑裁片不可用 frame={firstCrop!=null} layout={layer.ActiveLayoutId} map={live.Roi}");
        var same = player.Video;
        Task Observe(bool value) => session.ObserveGameAsync(() => Task.FromResult<bool?>(value));
        await Observe(true);
        await Observe(false);
        var pending = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldCheck = session.ObserveGameAsync(() => pending.Task);
        player.ToggleVisible();
        session.ShowPlayer();
        pending.SetResult(false);
        await oldCheck;
        if (!player.Visible) throw new InvalidOperationException("恢复后旧轮询隐藏了窗口");
        await Observe(true);
        await Observe(false);
        if (!player.Visible) throw new InvalidOperationException("一次漏检误隐藏");
        await Observe(false);
        await Task.Delay(450);
        if (player.Visible || player.Current?.Playing != false || layer.StillCurrent(paused))
            throw new InvalidOperationException("暂停状态隐藏失败");
        session.ShowPlayer();
        await player.CommandAsync("play");
        await WaitAsync(() => player.Current?.Playing == true, () => "恢复播放失败", 5);
        var beforeHide = player.Current!.Position;
        await Observe(true);
        await Observe(false);
        await Observe(false);
        await Task.Delay(850);
        if (player.Visible) throw new InvalidOperationException("播放状态隐藏失败");
        session.ShowPlayer();
        await WaitAsync(() => player.Visible && player.Video == same && player.Current is { Playing: true } state && state.Position > beforeHide + .45, () => "退出隐藏后恢复失败", 5);
        await WaitAsync(()=>player.Current!.Position>firstCrop.Time+4,()=>"回退测试播放超时",8);
        await player.CommandAsync("pause");
        await WaitAsync(()=>player.Current is {Playing:false, Seeking:false},()=>"回退测试暂停失败",5);
        var current=await layer.GuideMapAsync(player,player.Current!,default)
            ?? throw new InvalidOperationException("回退测试视频未就绪");
        await layer.VerifyFollowAsync(firstCrop,current);
        await WaitAsync(()=>player.Current is {Playing:false, Seeking:false} landing &&
            Math.Abs(landing.Position-firstCrop.Time)<.5,()=>"未回到确认的候选位置",8);
        await session.PlayAsync(new BiliVideo("BV1gNZMYREG8", 2));
        await WaitAsync(()=>player.Video?.Id=="BV1gNZMYREG8" && player.Current is {Ready:>=2,Playing:true,Position:>1},()=>$"穿山甲分 P 未就绪，分集={player.Video?.Part} ready={player.Current?.Ready} playing={player.Current?.Playing} time={player.Current?.Position} error={player.Current?.Error}",40);
        if (layer.ActiveLayoutId != "pangolin") throw new InvalidOperationException("未切到穿山甲布局，请核对作者元数据");
        await player.CommandAsync("seek", 18);
        await WaitAsync(() => player.Current is { Seeking: false, Playing: true, Position: >= 17 and < 22 }, () => "穿山甲视频定位失败", 8);
        await Task.Delay(450);
        var second = await layer.FindVideoMapAsync();
        if (second == null || second.Votes < 2 || second.Roi.CenterX is < .115 or > .155 || second.Roi.CenterY is < .22 or > .29)
            throw new InvalidOperationException($"穿山甲多帧标定失败 {second?.Roi}");
        var otherCrop=await layer.GuideMapAsync(player,player.Current!,default);
        if (otherCrop?.Patch == null)
            throw new InvalidOperationException($"穿山甲跟跑裁片不可用 frame={otherCrop!=null} layout={layer.ActiveLayoutId} map={second.Roi}");
        session.StopPlayer();
        using var output = new FileStream(report, FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(output, new
        {
            ok = true,
            followCrops = 2, followReentry = true, confirmedRewind = true,
            pangolin = second.Roi,
            pangolinVotes = second.Votes,
            displays = session.Screens.Length,
            target,
            simulated = !session.Layout.Dual,
            geometry = true,
            overlapped = true,
            sample = true,
            seek = true,
            rate,
            restored = true,
            live.Votes,
            live.Roi,
            pausedRoi = paused.Roi,
            hideAndRestore = true
        });
    }

    internal static async Task RunAsync(DesktopSession session, string report)
    {
        await session.ChangeDisplaysAsync("single", "", "");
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
            relativeJumpsStayOnPart = true, desktopClickThrough = true, immersion, sharedLoginForm = true, reportType = "public video smoke"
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
