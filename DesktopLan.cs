using System.Net;
using System.Text.Json;
using System.Windows.Threading;
using Gifa.Core;
using Gifa.Input;
using Gifa.Lan;

namespace Gifa;

internal sealed partial class DesktopSession
{
    private readonly DispatcherTimer lanTick = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private CancellationTokenSource? discovery;
    internal Link Network { get; private set; } = null!;
    internal bool LanHost => role == "host";
    internal bool LanClient => role == "client";
    internal bool RemoteReady => LanClient && Network.Connected && remote is { Part: > 0 } r && Request.Fresh(Environment.TickCount64, r.Echo);
    internal bool RemoteVisible => RemoteReady && remote!.Visible;
    internal string LanSummary { get; private set; } = "";
    internal string LanAddress { get; private set; } = "";
    internal bool DiscoveryFailed { get; private set; }
    private string role = "local";
    private bool connected, resumeLan;
    private Report? remote;
    private double remoteRate;
    private long holdStamp, mediaVersion = 1;
    private BiliVideo? sharedVideo;
    private bool hostFullscreen = true;
    private bool keyCapture;
    private long exitDue, disconnectedAt;
    private long lastExitId, exitId;
    private bool awaitingPair;
    private void RequestExitHide()
    {
        exitDue = Environment.TickCount64 + 10000;
        exitId = Random.Shared.NextInt64(1, long.MaxValue);
        SendLan("hide");
    }
    private double? ActiveHold => holdKeyboard || holdGamepad ? Settings.HoldRate : remoteRate > 0 ? remoteRate : null;

    private void InitializeLan()
    {
        resumeLan = monitorGame && Settings.LanRole != "local";
        Network = new Link(directory);
        Network.Received += ReceiveLan;
        Network.Changed += LinkChanged;
        lanTick.Tick += LanTick;
    }

    internal void RestoreLan()
    {
        if (!resumeLan || !Network.Ready || launcher == null) return;
        resumeLan = false;
        if (!Network.Paired)
        {
            Status("上次的局域网配对不可用。请重新配对，或选择回到本机。");
            return;
        }
        var address = Settings.LanRole == "host" ? Settings.LanAddress : Network.SavedHost;
        StartLan(Settings.LanRole, address, "");
    }

    private void LinkChanged()
    {
        if (exiting) return;
        RestoreLan();
        if (LanHost && Network.Ready)
        {
            if (!Network.Listening) StopDiscovery();
            else if (discovery == null && LanAddress != "127.0.0.1" &&
                Discovery.Local().FirstOrDefault(a => a.Address.ToString() == LanAddress) is { } current)
                StartDiscovery(current);
        }
        if (connected != Network.Connected)
        {
            connected = Network.Connected;
            ResetLanState();
            if (LanHost && connected && awaitingPair)
            {
                awaitingPair = false;
                hostFullscreen = true;
                RefreshScreens();
                _ = TryAsync(ApplyDisplaysAsync);
            }
        }
        if (connected && Network.Paired) RememberRole(role, LanAddress);
        launcher?.RefreshNetwork();
    }

    private void RememberRole(string mode, string address)
    {
        if (Settings.LanRole == mode && Settings.LanAddress == address) return;
        Settings.LanRole = mode;
        Settings.LanAddress = address;
        SaveSoon();
    }

    internal void StartLan(string mode, string address, string code)
    {
        if (exiting || (!Network.Ready && mode != "local") || mode is not ("client" or "host" or "local")) return;
        resumeLan = false;
        var hosting = mode == "host";
        var client = mode == "client";
        if ((hosting || client) && Network.Paired && hosting == !string.IsNullOrEmpty(Network.SavedHost))
        { Status("要互换角色，请先在两端解除原配对。"); return; }
        if (mode != "local" && bearings?.IsPlacingMarker == true) { Status("请先完成或取消方位摆放。"); return; }
        if (client && !Network.Paired && !Link.ValidCode(code))
        { Status("请输入播放端的完整配对码，包括前面的字母和数字。"); return; }
        var adapter = hosting ? Discovery.Local().FirstOrDefault(a => a.Address.ToString() == address) : null;
        var verificationLoopback = !monitorGame && address == "127.0.0.1";
        if (hosting && adapter == null && !verificationLoopback)
        { Status("本机地址不可用，请刷新网卡并重新选择。"); return; }
        if (client && !verificationLoopback && (!IPAddress.TryParse(address, out var ip) || !Discovery.Private(ip)))
        { Status("请填写播放端的局域网 IPv4 地址。"); return; }

        lanTick.Stop();
        StopDiscovery();
        Network.Stop();
        ResetLanState();
        if (client) StopPlayer();
        role = mode;
        LanAddress = address;
        DiscoveryFailed = false;
        awaitingPair = hosting && !Network.Paired;
        hostFullscreen = !awaitingPair;
        disconnectedAt = 0;
        lastExitId = 0;
        ResetGameWatch();
        bearings?.SetLanMode(hosting, client);
        RefreshScreens();
        _ = TryAsync(ApplyDisplaysAsync);
        if (mode == "local" || Network.Paired) RememberRole(mode, address);
        if (hosting) Network.StartHost(address);
        else if (client) Network.StartClient(address, code);
        if (hosting || client) lanTick.Start();
        launcher?.RefreshNetwork();
        launcher?.RefreshDisplays();
        Status(hosting ? "播放端已选择，请在本机打开攻略。" : client ? "游戏端已选择，等待播放端。" : "已切回本机模式。");
    }

    private void StartDiscovery(Discovery.Adapter adapter)
    {
        discovery = new();
        var token = discovery.Token;
        _ = Discovery.RespondAsync(adapter, token, () =>
        {
            if (token.IsCancellationRequested) return;
            DiscoveryFailed = true;
            launcher?.RefreshNetwork();
        });
    }

    private void StopDiscovery()
    {
        discovery?.Cancel();
        discovery?.Dispose();
        discovery = null;
    }

    private void ResetLanState()
    {
        mediaVersion++;
        sharedVideo = null;
        SetRemoteRate(0);
        if (LanClient)
        {
            shortcuts?.SetEnabled(false);
            holdKeyboard = holdGamepad = false;
            gamepads?.Update(null, false);
            bearings?.SetRemoteDirections(null, null);
            if (disconnectedAt == 0) disconnectedAt = Environment.TickCount64;
            ++watchVersion;
        }
        remote = null;
        LanSummary = "";
    }

    private void DisposeLan()
    {
        lanTick.Stop();
        StopDiscovery();
        Network.Changed -= LinkChanged;
        Network.Received -= ReceiveLan;
        Network.Dispose();
    }

    private void LanTick(object? sender, EventArgs args)
    {
        if (exiting) return;
        var now = Environment.TickCount64;
        if (remoteRate > 0 && !Request.Fresh(now, holdStamp)) SetRemoteRate(0);
        if (!LanClient || !Network.Connected) return;
        if (remote != null && !Request.Fresh(now, remote.Echo))
        {
            ResetLanState();
            LanSummary = "等待最新播放状态";
            launcher?.RefreshNetwork();
        }
        if (exitDue != 0 && now > exitDue) exitDue = 0;
        SendLan(exitDue != 0 && RemoteVisible ? "hide" : "sync");
    }

    private void SendLan(string op, int delta = 0)
    {
        if (!LanClient || !Network.Connected) return;
        var packet = new Request(Environment.TickCount64, remote?.At ?? 0, remote?.Media ?? 0, op,
            (holdKeyboard || holdGamepad) && RemoteVisible ? Settings.HoldRate : 0, delta, op == "hide" ? exitId : 0);
        if (!Network.Send(JsonSerializer.Serialize(packet)) && op != "sync") Status("连接繁忙，操作未发送。");
    }

    private void RemoteAction(PlayerAction action, InputPhase phase, bool gamepad)
    {
        if (phase == InputPhase.Pressed && action == PlayerAction.ToggleBearing) { ToggleMarker(); return; }
        if (action == PlayerAction.HoldRate)
        {
            bool down = phase == InputPhase.Pressed && RemoteVisible;
            if (gamepad) holdGamepad = down; else holdKeyboard = down;
        }
        else if (phase == InputPhase.Released) return;
        if (!RemoteReady) { Status("请先连接并在播放端打开攻略。"); return; }
        if (action == PlayerAction.ToggleVisible) exitDue = 0;
        if (Request.Action(action) is { } op)
            SendLan(op, action == PlayerAction.SeekBack ? -Settings.BackSeconds : action == PlayerAction.SeekForward ? Settings.ForwardSeconds : 0);
        else Status("浮窗交互设置请在播放端调整。");
    }

    private void ReceiveLan(string json)
    {
        if (exiting || !Network.Connected) return;
        var now = Environment.TickCount64;
        if (LanClient && Request.Decode<Report>(json) is { } report && report.Valid(now))
        {
            if (disconnectedAt != 0 && now - disconnectedAt > 15000) ResetGameWatch();
            disconnectedAt = 0;
            if (report.Ack == exitId || !report.Visible) exitDue = 0;
            var changed = remote?.Media != report.Media || remote?.Visible != report.Visible;
            var available = remote is { Part: > 0 };
            remote = report;
            if (changed)
            {
                shortcuts?.CancelHolds();
                holdKeyboard = holdGamepad = false;
                gamepads?.Update(null, false);
                if (!report.Visible) ResetGameWatch();
            }
            if (available != (report.Part > 0))
            {
                if (!keyCapture && shortcuts != null) ShortcutConflicts = shortcuts.SetEnabled(report.Part > 0).Conflicts;
                launcher?.RefreshShortcutStatus();
            }
            if (changed || available != (report.Part > 0)) RefreshPad();
            bearings?.SetRemoteDirections(RemoteVisible ? report.Arrow : null, RemoteVisible ? report.View : null);
            var label = report.Part == 0 ? "请在播放端打开攻略" :
                $"P{report.Part}  ·  {(!report.Visible ? "已隐藏" : report.Playing ? "播放中" : "暂停")}  ·  {(int)report.Position / 60}:{(int)report.Position % 60:00}  ·  {report.Rate:0.##}×";
            if (label != LanSummary) { LanSummary = label; launcher?.RefreshNetwork(); }
        }
        else if (LanHost && Request.Decode<Request>(json) is { Allowed: true } request)
        {
            if (sharedVideo != player?.Video)
            {
                sharedVideo = player?.Video;
                mediaVersion++;
                SetRemoteRate(0);
            }
            if (request.Media == mediaVersion && player is { Video: not null } active && Request.Fresh(now, request.Echo))
            {
                holdStamp = request.Echo;
                SetRemoteRate(active.Visible ? request.Hold : 0);
                if (request.Op == "hide")
                {
                    if (request.ExitId > 0 && request.ExitId != lastExitId)
                    {
                        lastExitId = request.ExitId;
                        HideAfterGameExit();
                    }
                }
                else if (request.Op != "sync") _ = TryAsync(() => ExecuteLanAsync(request));
            }
            var sample = player?.Current;
            var visible = player?.Visible == true;
            (double? arrow, double? view) = visible && sample is { Ready: >= 2, Seeking: false, Ended: false } && bearings != null
                ? bearings.ReadDirections() : (null, null);
            Network.Send(JsonSerializer.Serialize(new Report(request.Sent, now, mediaVersion, player?.Video?.Part ?? 0,
                visible, sample?.Playing == true, sample?.Position ?? 0, sample?.Rate ?? Settings.Rate, arrow, view, lastExitId)));
        }
    }

    private void SetRemoteRate(double value)
    {
        if (remoteRate == value) return;
        remoteRate = value;
        if (player is { } active)
        {
            _ = TryAsync(() => active.HoldAsync(ActiveHold));
            active.ShowFeedback($"播放速度 {ActiveHold ?? Settings.Rate}×");
        }
    }

    private async Task ExecuteLanAsync(Request request)
    {
        if (player is not { } active) return;
        switch (request.Op)
        {
            case "jump":
                if (await active.CommandAsync("jump", request.Delta) == "true")
                    active.ShowFeedback($"{request.Delta:+0;-0} 秒");
                break;
            case "visible": active.ToggleVisible(); break;
            case "toggle": await active.CommandAsync("toggle"); break;
            case "cycle": await RunActionAsync(PlayerAction.CycleRate); break;
            case "next": await RunActionAsync(PlayerAction.NextPart); break;
            case "previous": await RunActionAsync(PlayerAction.PreviousPart); break;
            case "fullscreen": await ToggleHostScreenAsync(); break;
        }
    }

    internal Task ToggleHostScreenAsync()
    {
        awaitingPair = false;
        hostFullscreen = !hostFullscreen;
        RefreshScreens();
        return ApplyDisplaysAsync();
    }

    private void RefreshPad() => gamepads?.Update(player, RemoteReady);
}
