using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows.Interop;
using System.Windows.Threading;
using Gifa.Core;
using Gifa.Input;
using Gifa.Playback;
using Gifa.Story;
using Forms = System.Windows.Forms;

namespace Gifa;

internal sealed partial class DesktopSession : IDisposable
{
    private readonly App app;
    private readonly string directory;
    private readonly SettingsStore storage;
    private readonly BiliClient metadataClient = new();
    private readonly Dictionary<string, BiliMetadata> known = new(StringComparer.Ordinal);
    private readonly DispatcherTimer saveTimer;
    private readonly WebSession web;
    private readonly ShortcutService? shortcuts;
    private readonly AutoStoryService? autoStory;
    private readonly Forms.NotifyIcon? tray;
    private Launcher? launcher;
    private BrowserPlayer? player;
    internal const string ReadyStatus = "选择视频后开始播放";
    private string status = ReadyStatus;
    private bool exiting;
    private bool disposed;
    private long playRequest;
    private double lastDisplayTime;
    private BiliVideo? latest;
    private bool holdKeyboard;
    private bool holdGamepad;

    internal AppSettings Settings { get; }
    internal BrowserPlayer? Player => player;
    internal IReadOnlyList<ShortcutBindingIssue> ShortcutConflicts { get; private set; } = [];
    private string? accountName;
    private bool accountChecked;
    internal bool LauncherVisible => launcher?.IsVisible == true;
    internal string DataDirectory => directory;
    internal string BrowserDataDirectory => web.UserDataFolder;
    internal Microsoft.Web.WebView2.Core.CoreWebView2? LoginBrowser => web.LoginBrowser;
    internal void CloseLogin() => web.Dispose();
    internal string StatusText => status;
    internal bool IsExiting => exiting;

    internal DesktopSession(App app, string directory, bool verification)
    {
        this.app = app;
        this.directory = directory;
        storage = new SettingsStore(directory);
        Settings = storage.Load();
        monitorGame = !verification;
        InitializeLan();
        InitializeDisplays();
        web = new WebSession(Path.Combine(directory, "WebView2"));
        saveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
        saveTimer.Tick += (_, _) => SaveNow();
        if (!verification)
        {
            autoStory = new AutoStoryService(Status);
            autoStory.SetEnabled(Settings.EnableAutoStory);
            shortcuts = new ShortcutService((action, phase) => _ = RunActionAsync(action, phase),
                () => launcher?.SuppressesHotkeys == true || player?.IsEditingChrome == true || bearings?.IsPlacingMarker == true || LoginBrowser != null,
                canRecover: action => action switch
                {
                    PlayerAction.ToggleVisible => player is { Visible: false } || RemoteReady && !RemoteVisible,
                    PlayerAction.TogglePassThrough => player?.Passthrough == true,
                    PlayerAction.ToggleImmersion => player?.Immersive == true,
                    _ => false
                });
            ShortcutConflicts = shortcuts.SetBindings(Settings.Shortcuts, allowPartial: true, gameOnly: Settings.GameOnlyHotkeys).Conflicts;
            tray = new Forms.NotifyIcon { Text = "GIFA", Visible = false };
            using var icon = new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
            tray.Icon = (System.Drawing.Icon)icon.Clone();
            tray.ContextMenuStrip = new Forms.ContextMenuStrip();
            tray.ContextMenuStrip.Items.Add("打开启动器", null, (_, _) => ShowLauncher());
            tray.ContextMenuStrip.Items.Add("显示 / 隐藏浮窗", null, (_, _) => _ = RunActionAsync(PlayerAction.ToggleVisible));
            tray.ContextMenuStrip.Items.Add("切换双屏 / 浮窗", null, (_, _) => _ = RunActionAsync(PlayerAction.ToggleDualScreen));
            tray.ContextMenuStrip.Items.Add("显示 / 隐藏方向", null, (_, _) => _ = RunActionAsync(PlayerAction.ToggleBearing));
            tray.ContextMenuStrip.Items.Add("关闭视频浮窗 / 停止双机游戏端", null, (_, _) => { if (LanClient) StartLan("local", "", ""); else StopPlayer(); });
            tray.ContextMenuStrip.Items.Add("退出 GIFA", null, (_, _) => Exit());
            tray.DoubleClick += (_, _) => ShowLauncher();
            tray.Visible = true;
        }
    }

    internal void ShowLauncher()
    {
        if (exiting) return;
        if (launcher is null)
        {
            launcher = new Launcher(this);
            launcher.SetAccountState(accountName);
            launcher.Status(status);
            launcher.Closed += (_, _) => launcher = null;
            app.MainWindow = launcher;
            AttachExtras(launcher);
            launcher.RefreshNetwork();
        }
        launcher.Show();
        if (launcher.WindowState == System.Windows.WindowState.Minimized) launcher.WindowState = System.Windows.WindowState.Normal;
        launcher.Activate();
    }

    internal void HideLauncher()
    {
        if (launcher is null) return;
        var window = launcher;
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(launcher, window) && !exiting)
            {
                web.Dispose();
                window.ForceClose();
            }
        }), DispatcherPriority.Background);
    }

    internal void Status(string text)
    {
        status = text;
        launcher?.Status(text);
    }

    internal async Task TryAsync(Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Status(error.Message); }
    }

    private async Task<BiliMetadata?> MetadataAsync(string id)
    {
        if (known.TryGetValue(id, out var value)) return value;
        var data = await metadataClient.ReadAsync(id);
        if (data is not null)
        {
            if (known.Count >= 160) known.Clear();
            known[id] = data;
            known[data.Id] = data;
        }
        return data;
    }

    internal async Task<bool> AddAsync(string input, bool play, string? folderId = null)
    {
        var initialExit = exitRevision;
        Status("正在读取 B 站视频信息…");
        var address = await metadataClient.ResolveAsync(input);
        if (address is null) { Status("请输入有效的 B 站视频链接、短链或 BV 号。"); return false; }
        var data = await MetadataAsync(address.Id);
        if (exiting) return false;
        var guide = GuideQueue.Add(Settings, address, data, folderId);
        SaveSoon();
        launcher?.RefreshAddedGuide(guide);
        if (play) await PlayAsync(new BiliVideo(guide.Id, address.Part), data, initialExit);
        else Status("已加入视频队列。");
        return true;
    }

    internal Launcher.PartChoice[] PartChoices(GuideEntry guide)
    {
        if (known.TryGetValue(guide.Id, out var info) && info.Parts.Count > 0)
            return info.Parts.Select(item => new Launcher.PartChoice(item.Number, $"P{item.Number} · {item.Title}")).ToArray();
        return Enumerable.Range(1, Math.Clamp(Math.Max(guide.Part, guide.PageCount), 1, 3000)).Select(part => new Launcher.PartChoice(part, $"P{part}")).ToArray();
    }

    internal async Task PlayAsync(BiliVideo requested, BiliMetadata? info = null, long? initialExit = null)
    {
        if (LanClient) { Status("请在播放端选片，或先切回本机模式。"); return; }
        initialExit ??= exitRevision;
        var token = ++playRequest;
        var metadata = info ?? await MetadataAsync(requested.Id);
        if (exiting || token != playRequest) return;
        var guide = GuideQueue.Find(Settings, requested.Id) ?? GuideQueue.Add(Settings, requested, metadata);
        var part = Math.Max(1, requested.Part);
        if (metadata?.Parts.Count > 0 && !metadata.Parts.Any(item => item.Number == part)) part = metadata.Parts[0].Number;
        var address = new BiliVideo(metadata?.Id ?? guide.Id, part);
        var resume = GuideQueue.Open(Settings, address, metadata);
        latest = address;
        SaveSoon();
        var active = EnsurePlayer();
        await ApplyDisplaysAsync();
        if (exiting || token != playRequest || player != active) return;
        bearings?.OpenGuide(address.Id, metadata?.OwnerId ?? 0, metadata?.Owner ?? guide.Owner);
        active.SetVideoTitle(guide.Title);
        active.SetPartOptions(PartChoices(guide).Select(choice => (choice.Number, choice.Label)).ToArray());
        await active.OpenAsync(address, resume, show: initialExit == exitRevision);
        if (exiting || token != playRequest || player != active) return;
        launcher?.RefreshQueue(address.Id);
        PartOpened(address, metadata);
    }

    private BrowserPlayer EnsurePlayer()
    {
        if (player is { } current) return current;
        var active = new BrowserPlayer(web, Settings, launcher is null ? IntPtr.Zero : new WindowInteropHelper(launcher).Handle);
        player = active;
        active.Sampled += OnSample;
        active.Notice += Status;
        active.PreferencesChanged += () => { SaveSoon(); launcher?.RefreshPreferences(); };
        active.PresentationChanged += OnPresentation;
        active.DualScreenFailed += () =>
        {
            if (player != active || active.DualScreen) return;
            if (LanHost) hostFullscreen = false;
            Layout = new(null, null, "未能载入全屏视频，暂用浮窗。");
            bearings?.SetGameScreen(null);
            launcher?.RefreshDisplays();
        };
        active.ExitDualRequested += () =>
        {
            if (player == active && LanHost) _ = TryAsync(ToggleHostScreenAsync);
            else if (player == active) _ = TryAsync(() => ChangeDisplaysAsync("single", Settings.GameScreen, Settings.VideoScreen));
        };
        active.Closed += PlayerWasClosed;
        active.LauncherRequested += ShowLauncher;
        active.LinkRequested += text => _ = TryAsync(() => AddAsync(text, true));
        active.PartRequested += part =>
        {
            if (ReferenceEquals(player, active) && active.Video is { } video && part != video.Part)
                _ = TryAsync(() => PlayAsync(video with { Part = part }));
        };
        active.RateRequested += () => _ = RunActionAsync(PlayerAction.CycleRate);
        active.LayoutRequested += id => bearings?.UsePreset(id);
        SyncPlayerLayouts();
        if (shortcuts is not null)
        {
            var result = shortcuts.SetEnabled(true);
            ShortcutConflicts = result.Conflicts;
            active.CanRecoverInput = result.ActiveBindings.ContainsKey(PlayerAction.TogglePassThrough.ToString());
            if (!result.Success) Status("部分全局按键不可用，检查快捷键设置。");
        }
        launcher?.RefreshShortcutStatus();
        return active;
    }

    private void OnSample(VideoSample sample, BiliVideo address)
    {
        if (!Equals(latest, address))
        {
            latest = address;
            known.TryGetValue(address.Id, out var metadata);
            bearings?.OpenGuide(address.Id, metadata?.OwnerId ?? 0, metadata?.Owner ?? GuideQueue.Find(Settings, address.Id)?.Owner);
            GuideQueue.UpdatePart(Settings, address, metadata?.Parts.FirstOrDefault(part => part.Number == address.Part)?.Title);
            if (GuideQueue.Find(Settings, address.Id) is { } guide)
                player?.SetPartOptions(PartChoices(guide).Select(choice => (choice.Number, choice.Label)).ToArray());
            PartOpened(address, metadata);
        }
        if (GuideQueue.Record(Settings, address, sample.Position, sample.Duration, sample.Ended)) SaveSoon();
        if (Math.Abs(lastDisplayTime - sample.Position) >= 1 || sample.Ended || sample.Kind is "pause" or "seeked")
        {
            lastDisplayTime = sample.Position;
            launcher?.RefreshSelection();
        }
        if (!accountChecked && player?.Core is { } browser)
        {
            accountChecked = true;
            _ = TryAsync(async () => SetAccount(await WebSession.HasSessionAsync(browser) ? string.Empty : null));
        }
        DrawExtras(sample, address);
    }

    private void OnPresentation()
    {
        if (player is not { Visible: true }) ResetGameWatch();
        if (player?.Bounds is { } bounds && !Equals(Settings.PlayerBounds, bounds)) { Settings.PlayerBounds = bounds; SaveSoon(); }
        launcher?.RefreshPlaybackActions();
        UpdateExtraVisibility();
    }

    private void PlayerWasClosed()
    {
        ResetGameWatch();
        player = null;
        remoteRate = 0;
        holdKeyboard = holdGamepad = false;
        shortcuts?.SetEnabled(false);
        ShortcutConflicts = [];
        launcher?.RefreshPlaybackActions();
        launcher?.RefreshShortcutStatus();
        UpdateExtraVisibility();
        SaveNow();
        Status("浮窗已关闭，进度已保留。");
    }

    internal async Task LoginAsync()
    {
        if (launcher is null) ShowLauncher();
        if (launcher is not { } owner) return;
        await web.OpenLoginAsync(owner, loggedIn => SetAccount(loggedIn ? string.Empty : null), () => _ = TryAsync(async () =>
        {
            if (player is { Video: { } video } active) await active.OpenAsync(video, active.Current?.Position ?? 0, active.Current?.Playing == true, show: active.Visible);
            Status("已登录 B 站。");
        }));
    }

    private void SetAccount(string? label)
    {
        accountName = label;
        launcher?.SetAccountState(label);
    }

    internal void StopPlayer()
    {
        ResetGameWatch();
        ++playRequest;
        if (player?.Bounds is { } bounds) Settings.PlayerBounds = bounds;
        player?.Dispose();
    }
    internal void ShowPlayer() { if (player is { } active) active.Show(); else Status("请先打开一个视频。"); }

    internal async Task RunActionAsync(PlayerAction action, InputPhase phase = InputPhase.Pressed, bool gamepad = false)
    {
        await TryAsync(async () =>
        {
            if (action is PlayerAction.FindRewind or PlayerAction.ConfirmRewind)
            {
                if (phase == InputPhase.Pressed && !LanHost && !LanClient && bearings is { } follow && GameForeground.IsActive())
                {
                    if (action == PlayerAction.FindRewind) await follow.FindRewindAsync();
                    else await follow.ConfirmRewindAsync(0);
                }
                return;
            }
            if (LanClient) { RemoteAction(action, phase, gamepad); return; }
            if (LanHost && action == PlayerAction.ToggleDualScreen)
            {
                if (phase == InputPhase.Pressed) await ToggleHostScreenAsync();
                return;
            }
            if (player is null && action == PlayerAction.ToggleImmersion && phase == InputPhase.Pressed)
                EnsurePlayer().Show();
            if (player is not { } active) return;
            if (active.DualScreen && action is PlayerAction.ToggleImmersion or PlayerAction.ToggleOpacity or PlayerAction.TogglePassThrough)
            {
                if (phase == InputPhase.Pressed) active.ShowFeedback("请先返回浮窗");
                return;
            }
            if (action == PlayerAction.HoldRate)
            {
                if (gamepad) holdGamepad = phase == InputPhase.Pressed;
                else holdKeyboard = phase == InputPhase.Pressed;
                await active.HoldAsync(ActiveHold);
                active.ShowFeedback($"播放速度 {(ActiveHold ?? Settings.Rate)}×");
                return;
            }
            if (phase == InputPhase.Released) return;
            switch (action)
            {
                case PlayerAction.TogglePlay: await active.CommandAsync("toggle"); break;
                case PlayerAction.SeekBack:
                case PlayerAction.SeekForward:
                    int delta = action == PlayerAction.SeekBack ? -Settings.BackSeconds : Settings.ForwardSeconds;
                    if (await active.CommandAsync("jump", delta) == "true")
                        active.ShowFeedback(delta > 0 ? $"快进 {delta} 秒" : $"后退 {-delta} 秒");
                    break;
                case PlayerAction.ToggleDualScreen:
                    await ChangeDisplaysAsync(active.DualScreen ? "single" : "dual", Settings.GameScreen, Settings.VideoScreen);
                    break;
                case PlayerAction.ToggleBearing:
                    ToggleMarker();
                    break;
                case PlayerAction.ToggleVisible: active.ToggleVisible(); break;
                case PlayerAction.TogglePassThrough: active.TogglePass(); break;
                case PlayerAction.ToggleOpacity: active.ToggleOpacity(); break;
                case PlayerAction.ToggleImmersion: await active.ToggleImmersionAsync(); break;
                case PlayerAction.PreviousPart:
                case PlayerAction.NextPart:
                    if (active.Video is { } video && GuideQueue.Find(Settings, video.Id) is { } guide)
                    {
                        var part = video.Part + (action == PlayerAction.NextPart ? 1 : -1);
                        if (part > 0 && part <= guide.PageCount) await PlayAsync(new BiliVideo(video.Id, part));
                        else Status("没有相邻分 P。");
                    }
                    break;
                case PlayerAction.CycleRate:
                    var speeds = new[] { 1d, 1.25, 1.5, 2d };
                    Settings.Rate = speeds[(Array.IndexOf(speeds, Settings.Rate) + 1) % speeds.Length];
                    await ApplyPlaybackSettingsAsync();
                    launcher?.RefreshPreferences();
                    active.ShowFeedback($"播放速度 {Settings.Rate}×");
                    Status($"常规倍速：{Settings.Rate}×");
                    break;
            }
        });
    }

    internal async Task ApplyPlaybackSettingsAsync()
    {
        SaveSoon();
        if (player is not { } active) return;
        active.ApplyWindowSettings();
        await active.HoldAsync(ActiveHold);
    }

    internal bool BeginKeyCapture()
    {
        if (player?.Passthrough == true) { Status("请先关闭穿透或沉浸模式。"); return false; }
        keyCapture = true;
        shortcuts?.SetEnabled(false);
        return true;
    }

    internal void EndKeyCapture()
    {
        keyCapture = false;
        if ((player is not null || RemoteReady) && shortcuts is not null)
        {
            var result = shortcuts.SetEnabled(true);
            ShortcutConflicts = result.Conflicts;
            if (player != null) player.CanRecoverInput = result.ActiveBindings.ContainsKey(PlayerAction.TogglePassThrough.ToString());
        }
        launcher?.RefreshShortcutStatus();
    }

    internal bool ConfigureKeys(Dictionary<string, string> bindings, bool? gameOnly = null)
    {
        if (player?.Passthrough == true) { Status("请先关闭穿透或沉浸模式。"); return false; }
        if (shortcuts is not null)
        {
            var result = shortcuts.SetBindings(bindings, allowPartial: false, gameOnly: gameOnly ?? Settings.GameOnlyHotkeys);
            if (!result.Success) { Status("快捷键存在冲突或无法识别，原设置保留。"); return false; }
            ShortcutConflicts = result.Conflicts;
            bindings = result.Bindings.ToDictionary(entry => entry.Key, entry => entry.Value);
            if (player is not null) player.CanRecoverInput = result.ActiveBindings.ContainsKey(PlayerAction.TogglePassThrough.ToString());
        }
        Settings.GameOnlyHotkeys = gameOnly ?? Settings.GameOnlyHotkeys;
        Settings.Shortcuts = bindings;
        RefreshPad();
        SaveSoon();
        Status("已保存快捷键。");
        return true;
    }

    internal void Exit(int exitCode = 0)
    {
        if (exiting) return;
        exiting = true;
        app.Shutdown(exitCode);
    }

    internal void SetAutoStory(bool enabled)
    {
        Settings.EnableAutoStory = enabled;
        autoStory?.SetEnabled(enabled);
        SaveSoon();
    }

    internal void SaveSoon() { if (!disposed && !saveTimer.IsEnabled) saveTimer.Start(); }
    private void SaveNow()
    {
        saveTimer.Stop();
        try { storage.Save(Settings); }
        catch (Exception error) { Status("设置保存失败：" + error.Message); }
    }

    internal void RequestElevation()
    {
        if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) { Status("当前已使用管理员身份。"); return; }
        try
        {
            var executable = Environment.ProcessPath ?? throw new IOException("找不到当前可执行文件。");
            var request = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" };
            request.ArgumentList.Add("--data-dir"); request.ArgumentList.Add(directory);
            request.ArgumentList.Add("--elevated");
            SaveNow();
            using var child = Process.Start(request);
            if (child is not null) Exit();
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { Status("已取消提权。"); }
        catch (Exception error) { Status("无法提权：" + error.Message); }
    }

    partial void AttachExtras(Launcher window);
    partial void PartOpened(BiliVideo video, BiliMetadata? metadata);
    partial void DrawExtras(VideoSample media, BiliVideo video);
    partial void UpdateExtraVisibility();
    partial void ReleaseExtras();

    public void Dispose()
    {
        if (disposed) return;
        disposed = exiting = true;
        autoStory?.Dispose();
        DisposeLan();
        StopDisplayWatch();
        StopPlayer();
        ReleaseExtras();
        web.Dispose();
        shortcuts?.Dispose();
        metadataClient.Dispose();
        if (tray is not null)
        {
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Icon?.Dispose();
            tray.Dispose();
        }
        launcher?.ForceClose();
        SaveNow();
    }
}
