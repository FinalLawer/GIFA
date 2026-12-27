using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Gifa.Core;
using Gifa.Input;

namespace Gifa;

// Two independent settings directories, a real TLS connection and a public video.
// Never starts discovery or reads the user's normal browser or game.
internal static class LanProbe
{
    internal static async Task RunAsync(App app, DesktopSession host, string report)
    {
        const string loop = "127.0.0.1";
        var path = Directory.CreateDirectory(Path.Combine(host.DataDirectory, "peer")).FullName;
        using var client = new DesktopSession(app, path, verification: true);
        host.Settings.EnableBearing = host.Settings.EnableViewBearing = true;
        host.BearingTools!.OptionsChanged();
        client.Settings.EnableBearing = client.Settings.EnableViewBearing = true;
        client.ShowLauncher();
        client.ToggleMarker();
        host.Settings.Muted = true;
        host.Settings.Volume = 0;
        host.Settings.HoldRate = client.Settings.HoldRate = 2;
        client.Settings.HideOnGameExit = true;
        client.Settings.ForwardSeconds = 10;
        client.Settings.BackSeconds = 3;
        Task Wait(Func<bool> test, string label, int seconds = 8) =>
            DesktopProbe.WaitAsync(test, () => $"{label} · {host.Network.Status} · {client.Network.Status} · {client.LanSummary} · {host.StatusText}", seconds);

        await Wait(() => host.Network.Ready && client.Network.Ready, "读配对");
        host.StartLan("host", loop, "");
        await Wait(() => host.Network.Code.Length > 0, "启动播放端");
        client.StartLan("client", loop, host.Network.Code);
        await Wait(() => host.Network.Connected && client.Network.Connected && client.LanSummary.Length > 0, "配对");
        if (client.Player != null || client.RemoteReady) throw new InvalidOperationException("空播放端状态错误");
        await host.PlayAsync(new BiliVideo("BV1KZ4y1Z7tJ", 1));
        var player = host.Player ?? throw new InvalidOperationException("未启动播放器");
        await Wait(() => client.RemoteVisible && player.Current is { Ready: >= 2, Playing: true, Position: > 1 }, "播放", 42);
        if (!player.DualScreen || client.Player != null) throw new InvalidOperationException("两端布局错误");
        await player.CommandAsync("seek", 20);
        await Wait(() => player.Current is { Position: >= 19, Seeking: false } &&
            client.BearingTools!.ReadDirections() is { Arrow: not null } or { View: not null }, "远端角度", 16);
        var angles = client.BearingTools!.ReadDirections();
        var sw = Stopwatch.StartNew();
        await client.RunActionAsync(PlayerAction.TogglePlay);
        await Wait(() => player.Current?.Playing == false, "暂停");
        var at = player.Current!.Position;
        await client.RunActionAsync(PlayerAction.SeekForward);
        await Wait(() => player.Current is { Seeking: false } sample && Math.Abs(sample.Position - at - 10) < 1, "前进");
        await client.RunActionAsync(PlayerAction.SeekBack);
        await Wait(() => player.Current is { Seeking: false } sample && Math.Abs(sample.Position - at - 7) < 1, "后退");
        await client.RunActionAsync(PlayerAction.TogglePlay);
        await Wait(() => player.Current?.Playing == true, "恢复播放");
        await client.RunActionAsync(PlayerAction.HoldRate);
        await Wait(() => player.Current?.Rate == 2, "长按");
        await Task.Delay(1050);
        if (player.Current?.Rate != 2) throw new InvalidOperationException("长按意外中断");
        await client.RunActionAsync(PlayerAction.HoldRate, InputPhase.Released);
        await Wait(() => player.Current?.Rate == 1, "松开");
        await client.RunActionAsync(PlayerAction.HoldRate, gamepad: true);
        await Wait(() => player.Current?.Rate == 2, "手柄动作");
        Task Observe(bool running) => client.ObserveGameAsync(() => Task.FromResult<bool?>(running));
        await Observe(true);
        host.Network.Stop();
        await Wait(() => !client.RemoteReady && player.Current?.Rate == 1 &&
            client.BearingTools.ReadDirections() == (null, null), "断线清理");
        if (host.Settings.Rate != 1) throw new InvalidOperationException("临时倍速写入设置");
        await Wait(() => host.Network.Ready, "停止");
        host.Network.StartHost(loop);
        await Wait(() => client.RemoteVisible, "自动重连", 15);
        await Observe(false);
        await Observe(false);
        await Wait(() => !player.Visible && !client.RemoteVisible, "重连后退出联动");
        await client.RunActionAsync(PlayerAction.ToggleVisible);
        await Wait(() => player.Visible && client.RemoteVisible && player.Current?.Playing == true, "恢复显示");
        await client.RunActionAsync(PlayerAction.ToggleDualScreen);
        await Wait(() => !player.DualScreen, "远程浮窗");
        await client.RunActionAsync(PlayerAction.ToggleDualScreen);
        await Wait(() => player.DualScreen, "远程全屏");
        await client.RunActionAsync(PlayerAction.NextPart);
        await Wait(() => player.Video?.Part == 2 && player.Current is { Ready: >= 2 } && client.LanSummary.StartsWith("P2 "), "远程切 P", 38);
        client.StartLan("local", "", "");
        await Wait(() => !host.Network.Connected && !client.LanClient && client.BearingTools.ReadDirections() == (null, null), "退出双机");
        host.StartLan("local", "", "");
        host.StopPlayer();
        using var output = new FileStream(report, FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(output, new
        {
            ok = true,
            loopback = true,
            angles.Arrow,
            angles.View,
            seekBack = 3,
            seekForward = 10,
            part = 2,
            rateRestored = true,
            reconnected = true,
            gameExitSimulated = true,
            fullscreen = true,
            clientPlayerAbsent = client.Player == null,
            elapsedMs = sw.ElapsedMilliseconds
        });
    }
}
