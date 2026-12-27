using Gifa.Core;
using Gifa.Input;
using Microsoft.Win32;
using System.Windows.Threading;

namespace Gifa;

internal sealed partial class DesktopSession
{
    private long displayRevision;
    private readonly DispatcherTimer displayTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    internal DisplayTarget[] Screens { get; private set; } = [];
    internal DisplayPlan Layout { get; private set; } = new(null, null, "");
    internal bool MarkerHidden { get; private set; }

    private void InitializeDisplays()
    {
        RefreshScreens();
        displayTimer.Tick += CheckDisplays;
        displayTimer.Start();
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
    }

    private void StopDisplayWatch()
    {
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        displayTimer.Stop();
    }

    private readonly bool monitorGame;
    private readonly GameExit gameExit = new();
    private bool pollingGame;
    private long nextGameCheck, watchVersion;

    internal void ResetGameWatch()
    {
        exitDue = 0;
        watchVersion++;
        gameExit.Reset();
        nextGameCheck = 0;
    }

    private async Task CheckGameAsync()
    {
        if (!monitorGame || pollingGame || !Settings.HideOnGameExit ||
            !CanWatchExit || Environment.TickCount64 < nextGameCheck) return;
        nextGameCheck = Environment.TickCount64 + 1100;
        await ObserveGameAsync(() => Task.Run(GameExit.Running));
    }

    private bool CanWatchExit => LanClient ? RemoteVisible : !LanHost && player is { Visible: true };

    internal async Task ObserveGameAsync(Func<Task<bool?>> read)
    {
        if (pollingGame || !CanWatchExit || !Settings.HideOnGameExit) return;
        var active = player;
        pollingGame = true;
        var token = watchVersion;
        var request = playRequest;
        try
        {
            var running = await read();
            if (!exiting && watchVersion == token && playRequest == request && player == active && CanWatchExit &&
                Settings.HideOnGameExit && gameExit.Observe(running))
            {
                if (LanClient) RequestExitHide();
                else HideAfterGameExit();
            }
        }
        finally { pollingGame = false; }
    }

    private long exitRevision;

    internal void HideAfterGameExit()
    {
        if (player is not { Visible: true } active) return;
        exitRevision++;
        active.ToggleVisible();
        Status("原神已退出，攻略窗已隐藏。可从托盘恢复。");
    }

    private bool displayDirty;
    private IntPtr lastForeground;
    private bool gameActive;
    private void DisplayChanged(object? sender, EventArgs args) =>
        app.Dispatcher.BeginInvoke(new Action(() => displayDirty = true));

    private void RefreshScreens()
    {
        Screens = DisplayTarget.Connected();
        Layout = DisplayPlan.Resolve(Screens, Settings.ScreenMode, Settings.GameScreen, Settings.VideoScreen);
        if (LanHost)
        {
            var screen = hostFullscreen ? Screens.FirstOrDefault(x => x.Id == Settings.VideoScreen) ??
                Screens.FirstOrDefault(x => x.Primary) ?? Screens.FirstOrDefault() : null;
            Layout = new(null, screen, screen != null ? $"攻略全屏 · {screen.Name}" : "攻略浮窗");
        }
        else if (LanClient)
        {
            var target = Screens.FirstOrDefault(x => x.Id == Settings.GameScreen);
            var foreground = GameForeground.GetForegroundWindow();
            if (Settings.ScreenMode != "dual" && GameForeground.IsActive(foreground))
                target = Screens.FirstOrDefault(s => s.Bounds == System.Windows.Forms.Screen.FromHandle(foreground).Bounds);
            target ??= Settings.ScreenMode == "dual" && Settings.GameScreen.Length > 0 ? null :
                Screens.FirstOrDefault(s => s.Primary) ?? Screens.FirstOrDefault();
            Layout = new(target, null, target == null ? "游戏屏未连接，请重新选择。" : $"游戏方向 · {target.Name}");
        }
    }

    private void CheckDisplays(object? sender, EventArgs args)
    {
        if (exiting) return;
        _ = TryAsync(CheckGameAsync);
        if (Settings.EnableGamepad && Settings.GameOnlyHotkeys) RefreshPad();
        if (!displayDirty)
        {
            if (LanHost) return;
            if (LanClient)
            {
                if (Settings.ScreenMode == "dual" || bearings?.IsPlacingMarker == true) return;
                var hwnd = GameForeground.GetForegroundWindow();
                if (!GameForeground.IsActive(hwnd)) return;
                var gameBounds = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
                if (gameBounds != Layout.Game?.Bounds)
                {
                    RefreshScreens();
                    _ = TryAsync(ApplyDisplaysAsync);
                }
                return;
            }
            // Auto mode follows the foreground game. Never change a manually selected pair.
            if (Settings.ScreenMode != "auto" || player == null || Screens.Length < 2 ||
                bearings?.IsPlacingMarker == true || !Layout.Dual) return;
            var foreground = GameForeground.GetForegroundWindow();
            if (foreground != lastForeground)
            {
                lastForeground = foreground;
                gameActive = GameForeground.IsActive(foreground);
            }
            if (!gameActive) return;
            var bounds = System.Windows.Forms.Screen.FromHandle(foreground).Bounds;
            if (bounds == Layout.Game?.Bounds) return;
            var target = Screens.FirstOrDefault(s => s.Bounds == bounds);
            if (target == null || !GameForeground.IsActive(foreground)) return;
            Layout = DisplayPlan.Resolve(Screens, "auto", target.Id, "");
            _ = TryAsync(ApplyDisplaysAsync);
            return;
        }
        displayDirty = false;
        RefreshScreens();
        _ = TryAsync(ApplyDisplaysAsync);
    }

    internal async Task ChangeDisplaysAsync(string mode, string game, string video)
    {
        Settings.ScreenMode = mode;
        Settings.GameScreen = game;
        Settings.VideoScreen = video;
        RefreshScreens();
        SaveNow();
        await ApplyDisplaysAsync();
        Status(Layout.Status);
    }

    private async Task ApplyDisplaysAsync()
    {
        if (exiting) return;
        // Native placement is synchronous. A pending page script must not block monitor removal.
        var revision = ++displayRevision;
        var plan = Layout;
        var active = player;
        var apply = active?.SetDualScreenAsync(plan.Video?.Bounds) ?? Task.CompletedTask;
        if (plan.Video != null && active is { DualScreen: false })
            Layout = new(null, null, "全屏未能启动，已返回浮窗。请检查「屏幕与浮窗」。");
        bearings?.SetGameScreen(Layout.Game);
        launcher?.RefreshDisplays();
        launcher?.RefreshPlaybackActions();
        UpdateExtraVisibility();
        await apply;
        if (!exiting && revision == displayRevision && active == player)
            launcher?.RefreshPlaybackActions();
    }

    internal void ToggleMarker()
    {
        if (!Settings.EnableBearing && !Settings.EnableViewBearing && bearings?.Following != true)
        {
            Status("请在「小地图与跟跑」开启方向或位置标记。");
            player?.ShowFeedback("请先开启方向或位置标记");
            return;
        }
        MarkerHidden = !MarkerHidden;
        bearings?.SetHidden(MarkerHidden);
        launcher?.RefreshDisplays();
        player?.ShowFeedback(MarkerHidden ? "已隐藏方向标记" : "已显示方向标记");
    }
}
