using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using Gifa.Core;
using Microsoft.Web.WebView2.Core;

namespace Gifa.Playback;

internal sealed record VideoSample(string Kind, string Url, string Title, int Ready, double Position, double Duration,
    bool Playing, bool Ended, bool Seeking, double Volume, bool Muted, double Rate,
    int Width, int Height, int Error, int Frames, int Dropped, string Subtitle)
{
    public int MediaRevision { get; init; }
    public bool? MediaMatchesPart { get; init; }
}

internal sealed class BrowserPlayer : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<Task<string>> Bridge = new(async () =>
        (await ReadScriptAsync("Gifa.BearingBuffer.js")) + "\n" + await ReadScriptAsync("Gifa.VideoBridge.js"));

    private static async Task<string> ReadScriptAsync(string name)
    {
        using var stream = typeof(BrowserPlayer).Assembly.GetManifestResourceStream(name)
            ?? throw new IOException("播放桥接资源缺失");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
    private readonly WebSession session;
    private readonly AppSettings settings;
    private readonly NativeVideoWindow window;
    private readonly PlaybackChrome chrome;
    private readonly DispatcherTimer fade;
    private readonly DispatcherTimer loadTimeout;
    private bool loadPending;
    private bool loadFailed;
    private bool documentReady;
    private double retryPosition;
    private Task? initialization;
    private CoreWebView2Controller? controller;
    private bool disposed;
    private bool configured;
    private bool autoplay;
    private bool keepPausedOnReady;
    private bool pass;
    private bool dimmed;
    private bool translucent;
    private double? hold;
    private double resume;
    private long resumeAttemptAt;
    private long preparationAttemptAt;
    private int resumeAttempts;
    private bool applyingInitialPreferences;
    private double aspect = 16d / 9;
    private BiliVideo? expected;
    private ulong navigationId;
    private bool expectNavigation;

    public event Action<VideoSample, BiliVideo>? Sampled;
    public event Action<string>? Notice;
    public event Action? Closed;
    public event Action? PresentationChanged;
    public event Action? PreferencesChanged;
    public event Action? LauncherRequested;
    public event Action<string>? LinkRequested;
    public event Action<int>? PartRequested;
    public event Action? RateRequested;
    public event Action<string>? LayoutRequested;
    public IntPtr Handle => window.Handle;
    public bool IsEditingChrome => !disposed && chrome.IsEditing;
    public CoreWebView2? Core => controller?.CoreWebView2;
    public VideoSample? Current { get; private set; }
    public bool Visible => window.Visible;
    public bool Immersive => window.Immersive;
    public bool Passthrough => window.PassThrough;
    public bool CanRecoverInput { get; set; } = true;
    public string? Url => Core?.Source;
    public BiliVideo? Video { get; private set; }

    public BrowserPlayer(WebSession session, AppSettings settings, IntPtr near)
    {
        this.session = session;
        this.settings = settings;
        window = new NativeVideoWindow(settings.PlayerBounds, near);
        try { chrome = new PlaybackChrome(window); }
        catch { window.Dispose(); throw; }
        window.GeometryChanged += GeometryChanged;
        window.VisibilityChanged += OnVisibility;
        window.Closed += Release;
        chrome.LauncherRequested += () => RunChrome(() => LauncherRequested?.Invoke());
        chrome.LinkRequested += text => RunChrome(() =>
        {
            if (text.Length == 0) Notice?.Invoke("先粘贴一个视频链接。");
            else LinkRequested?.Invoke(text);
        });
        chrome.PartRequested += number => RunChrome(() => PartRequested?.Invoke(number));
        chrome.LayoutRequested += id => RunChrome(() => LayoutRequested?.Invoke(id));
        chrome.RateRequested += () => RunChrome(() => RateRequested?.Invoke());
        chrome.PlayRequested += () => _ = RunChromeAsync(() => CommandAsync("toggle"));
        chrome.SeekRequested += position => _ = RunChromeAsync(() => CommandAsync("seek", position));
        chrome.JumpRequested += seconds => _ = RunChromeAsync(() => CommandAsync("jump", seconds));
        chrome.SeekUnavailable += () => Notice?.Invoke("视频还没准备好。");
        chrome.MuteRequested += () => _ = RunChromeAsync(ToggleMutedAsync);
        chrome.RetryRequested += () => _ = RunChromeAsync(RetryAsync);
        chrome.BrowserRequested += () => RunChrome(OpenInBrowser);
        chrome.PaintPreferences(settings.Rate, hold, settings.Muted || settings.Volume == 0);
        fade = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(125) };
        fade.Tick += (_, _) =>
        {
            chrome.CheckIdle();
            var next = window.Immersive && settings.HoverFade && window.CursorInside();
            if (next == dimmed) return;
            dimmed = next;
            ApplyFrame();
        };
        loadTimeout = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(22) };
        loadTimeout.Tick += (_, _) =>
        {
            loadTimeout.Stop();
            if (loadPending) ShowLoadFailure(documentReady ? "B 站播放页已打开，视频读取超时" : "B 站播放页打开超时");
        };
    }

    public WindowBounds? Bounds => window.SaveBounds();

    public void SetPartOptions(IReadOnlyList<(int Number, string Label)> parts)
    {
        if (!disposed) chrome.SetPartOptions(parts, Video?.Part);
    }

    public void SetLayoutOptions(IReadOnlyList<(string Id, string Name)> layouts, string? activeId, bool showPicker)
    {
        if (!disposed) chrome.SetLayoutOptions(layouts, activeId, showPicker);
    }

    public void SetVideoTitle(string title)
    {
        if (disposed) return;
        var normalized = title.Trim();
        if (normalized.Length > 256) normalized = normalized[..256];
        chrome.SetTitle(normalized);
        window.SetTitle(normalized);
    }

    private void RunChrome(Action action)
    {
        if (disposed) return;
        try { action(); }
        catch (Exception error) { if (!disposed) Notice?.Invoke(error.Message); }
    }

    private async Task RunChromeAsync(Func<Task> action)
    {
        if (disposed) return;
        try { await action(); }
        catch (Exception error) { if (!disposed) Notice?.Invoke(error.Message); }
    }

    private async Task ToggleMutedAsync()
    {
        settings.Muted = !settings.Muted;
        PreferencesChanged?.Invoke();
        await ApplyPreferencesAsync();
    }

    private Task RetryAsync() => loadFailed && (expected ?? Video) is { } retry
        ? OpenAsync(retry, retryPosition, autoplay) : Task.CompletedTask;

    private void OpenInBrowser()
    {
        if ((expected ?? Video) is not { } video || BrowserAddress(video) is not { } uri) return;
        using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private static Uri? BrowserAddress(BiliVideo video)
    {
        var uri = video.Url;
        return WebSession.Allowed(uri.AbsoluteUri, false) && BiliAddress.VideoFromLink(uri) is not null ? uri : null;
    }

    private async Task EnsureBrowserAsync()
    {
        var environment = await session.GetEnvironmentAsync();
        if (disposed) throw new ObjectDisposedException(nameof(BrowserPlayer));
        var created = await environment.CreateCoreWebView2ControllerAsync(window.Handle);
        if (disposed) { created.Close(); throw new ObjectDisposedException(nameof(BrowserPlayer)); }
        controller = created;
        try
        {
            created.IsVisible = false;
            created.DefaultBackgroundColor = System.Drawing.Color.Black;
            var core = created.CoreWebView2;
            WebSession.Secure(core);
            core.ProcessFailed += OnProcessFailed;
            var captureAtStart = settings.EnableBearing || settings.EnableViewBearing ? "true" : "false";
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                $"(() => {{\nconst gifaBearingAtStart = {captureAtStart};\n{await Bridge.Value}\n}})();");
            if (disposed) throw new ObjectDisposedException(nameof(BrowserPlayer));
            if (!ReferenceEquals(controller, created)) throw new InvalidOperationException("播放页进程已退出，请重试。");
            core.NavigationStarting += OnNavigation;
            core.NavigationCompleted += OnNavigationCompleted;
            core.WebMessageReceived += Receive;
            GeometryChanged();
            OnVisibility();
        }
        catch
        {
            if (ReferenceEquals(controller, created)) ReleaseBrowser();
            throw;
        }
    }

    public async Task OpenAsync(BiliVideo video, double position, bool play = true)
    {
        var request = video with { };
        if (disposed) return;
        expected = request;
        resume = Math.Max(0, position);
        resumeAttemptAt = 0;
        resumeAttempts = 0;
        autoplay = play;
        keepPausedOnReady = !play;
        configured = false;
        applyingInitialPreferences = false;
        expectNavigation = true;
        Video = request;
        Current = null;
        try
        {
            SetVideoTitle(request.Id);
            chrome.SetCurrentPart(request.Part);
            BeginLoad(request);
            window.SetPinned(settings.Pinned);
            window.Show();
            if (window.Immersive) window.FitImmersion(aspect);
            ApplyFrame();
            Notice?.Invoke("正在打开 B 站播放页…");
            await (initialization ??= EnsureBrowserAsync());
            if (disposed || !ReferenceEquals(expected, request)) return;
            if (Core is not { } core) throw new InvalidOperationException("播放页未初始化。");
            core.IsMuted = true;
            core.Navigate(BiliAddress.VideoUrl(request.Id, request.Part, play).AbsoluteUri);
        }
        catch (Exception error)
        {
            if (disposed || !ReferenceEquals(expected, request)) return;
            if (initialization?.IsFaulted == true) initialization = null;
            StartupLog.Write("打开播放页失败", error);
            ShowLoadFailure("无法打开播放页：" + error.Message);
        }
    }

    private void BeginLoad(BiliVideo video)
    {
        loadPending = true;
        loadFailed = documentReady = false;
        preparationAttemptAt = 0;
        chrome.BeginLoad(video.Url.AbsoluteUri);
        chrome.PaintPreferences(settings.Rate, hold, settings.Muted || settings.Volume == 0);
        UpdateBrowserVisibility();
        loadTimeout.Stop();
        loadTimeout.Start();
    }

    private void ShowLoadFailure(string error)
    {
        if (disposed || loadFailed) return;
        loadPending = false;
        loadFailed = true;
        loadTimeout.Stop();
        retryPosition = Current?.Position ?? resume;
        Current = null;
        var video = expected ?? Video;
        var canOpen = video is not null && BiliAddress.NormalizeId(video.Id) is not null && BrowserAddress(video) is not null;
        chrome.ShowFailure(error, "可重试，或在默认浏览器中查看 B 站提示。", canOpen);
        UpdateBrowserVisibility();
        PresentationChanged?.Invoke();
        Notice?.Invoke(error);
    }

    private void OnNavigation(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (disposed || args.Cancel) return;
        navigationId = args.NavigationId;
        expectNavigation = false;
        if (BiliAddress.Parse(args.Uri) is { } upcoming && !Equals(upcoming, expected))
        {
            if (expected?.Id.StartsWith("av", StringComparison.Ordinal) != true || !args.IsRedirected || upcoming.Part != expected.Part)
            {
                resume = 0;
                keepPausedOnReady = false;
            }
            expected = upcoming;
        }
        if (!loadPending && expected is { } video)
        {
            Current = null;
            BeginLoad(video);
        }
        configured = applyingInitialPreferences = false;
        if (Core is not null) Core.IsMuted = true;
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (disposed || args.NavigationId != navigationId || expectNavigation) return;
        documentReady = args.IsSuccess;
        if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            ShowLoadFailure($"播放页加载失败：{args.WebErrorStatus}");
        else if (args.HttpStatusCode >= 400) ShowLoadFailure($"B 站页面返回 HTTP {args.HttpStatusCode}");
        else if (documentReady) UpdateBrowserVisibility();
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        var kind = args.ProcessFailedKind;
        if (kind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
        var failedController = controller;
        _ = fade.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (disposed || failedController is null || !ReferenceEquals(controller, failedController)) return;
            StartupLog.Write($"WebView2 播放进程退出（{kind}）");
            if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                ReleaseBrowser();
                initialization = null;
            }
            ShowLoadFailure("播放页进程已退出，请重试。");
        }));
    }

    private async void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (disposed || expectNavigation || !WebSession.Allowed(args.Source, false)) return;
        try
        {
            var message = args.WebMessageAsJson;
            if (message.Length > 8_192) return;
            using var document = JsonDocument.Parse(message);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String || type.GetString() != "gifa-video") return;
            var sample = JsonSerializer.Deserialize<VideoSample>(message, Json);
            if (sample is null || BiliAddress.Parse(args.Source) is not { } source || BiliAddress.Parse(sample.Url) is not { } address ||
                source.Id != address.Id || !Valid(sample) || ((loadPending || loadFailed) && !Equals(expected, address))) return;
            if (sample.Error > 0)
            {
                ShowLoadFailure($"视频读取失败（媒体错误 {sample.Error}）");
                return;
            }
            if (sample.Ready < 2)
            {
                if (Current is not null && (sample.Seeking || sample.Kind is "loadstart" or "emptied" or "media" or "navigation"))
                {
                    Current = null;
                    PresentationChanged?.Invoke();
                }
                var now = Environment.TickCount64;
                if (loadPending && autoplay && !sample.Playing && (preparationAttemptAt == 0 || now - preparationAttemptAt >= 800))
                {
                    preparationAttemptAt = now;
                    await CommandAsync("prepare");
                }
                return;
            }
            if (loadPending || loadFailed)
            {
                loadPending = loadFailed = false;
                loadTimeout.Stop();
                chrome.ShowMedia();
                UpdateBrowserVisibility();
            }
            if (Video is { } old && (old.Id != address.Id || old.Part != address.Part))
            {
                if (!Equals(expected, address))
                {
                    resume = 0;
                    keepPausedOnReady = false;
                }
                configured = false;
            }
            Video = expected = address;
            chrome.SetCurrentPart(address.Part);
            chrome.PaintSample(sample);
            if (sample.Width > 0 && sample.Height > 0)
            {
                var next = (double)sample.Width / sample.Height;
                if (Math.Abs(aspect - next) > .002) { aspect = next; if (window.Immersive) window.FitImmersion(aspect); }
            }
            var startedSeeking = sample.Seeking && Current?.Seeking != true;
            Current = sample;
            if (startedSeeking) PresentationChanged?.Invoke();
            if (!configured)
            {
                configured = true;
                var navigation = navigationId;
                // Preserving pause is a one-shot instruction for this explicit open, not a policy for later parts.
                bool? play = autoplay ? true : keepPausedOnReady ? false : null;
                keepPausedOnReady = false;
                applyingInitialPreferences = true;
                try
                {
                    await CommandAsync("ready", Preferences(play));
                    if (disposed || navigation != navigationId || expectNavigation) return;
                    await CommandAsync("compact", window.Immersive);
                    await CommandAsync("subtitles", settings.EnableSubtitle && window.Visible);
                    if (!disposed && navigation == navigationId && !expectNavigation && Core is not null)
                    {
                        Core.IsMuted = false;
                        if (sample.Title is { Length: > 0 and <= 256 } title && title is not "哔哩哔哩") SetVideoTitle(title);
                        Notice?.Invoke("B 站网页已就绪");
                    }
                }
                finally { if (navigation == navigationId) applyingInitialPreferences = false; }
                // Initial subtitle replies can arrive while setup messages are still suppressed (also when paused).
                if (!disposed && navigation == navigationId && !expectNavigation && (resume > .5 || settings.EnableSubtitle && window.Visible))
                    await CommandAsync("sample");
                return;
            }
            if (applyingInitialPreferences) return;
            if (sample.Kind == "resume-login")
                Notice?.Invoke(window.Immersive ? "B 站弹出了登录提示，请退出沉浸后在网页中处理。" : "B 站弹出了登录提示，请在播放页处理后继续。");
            if (resume > .5)
            {
                var target = sample.Duration > 0 ? Math.Min(resume, Math.Max(0, sample.Duration - 1)) : resume;
                if (!sample.Seeking && Math.Abs(sample.Position - target) <= .8) resume = 0;
                else if (sample.Duration > 0 && !sample.Seeking)
                {
                    var now = Environment.TickCount64;
                    if (resumeAttemptAt != 0 && now - resumeAttemptAt < 800) return;
                    if (resumeAttempts >= 5)
                    {
                        resume = 0;
                        Notice?.Invoke("B 站未接受保存的续播位置，可手动拖动进度。");
                    }
                    else
                    {
                        resumeAttempts++;
                        resumeAttemptAt = now;
                        await CommandAsync("restorePosition", target);
                        return;
                    }
                }
                else return;
            }
            if (sample.Kind == "volumechange" && (settings.Muted != sample.Muted || Math.Abs(settings.Volume - sample.Volume) > .002))
            {
                settings.Muted = sample.Muted;
                settings.Volume = sample.Volume;
                PreferencesChanged?.Invoke();
            }
            if (sample.Kind == "rate-selected" && hold is null && Math.Abs(settings.Rate - sample.Rate) > .002)
            {
                settings.Rate = sample.Rate;
                chrome.PaintPreferences(settings.Rate, hold, settings.Muted || settings.Volume == 0);
                PreferencesChanged?.Invoke();
            }
            if (!sample.Seeking && (resume <= 0 || sample.Position >= resume - 1)) Sampled?.Invoke(sample, address);
        }
        catch (Exception error) { if (!disposed && !expectNavigation) Notice?.Invoke("播放同步：" + error.Message); }
    }

    private static bool Valid(VideoSample value) => value.Ready is >= 0 and <= 4 &&
        double.IsFinite(value.Position) && value.Position is >= 0 and < 604800 &&
        double.IsFinite(value.Duration) && value.Duration is >= 0 and < 604800 &&
        value.Volume is >= 0 and <= 1 && value.Rate is >= .25 and <= 3 && value.Subtitle is { Length: <= 500 };

    private object Preferences(bool? play = null) => new
    {
        volume = settings.Volume, muted = settings.Muted, rate = settings.Rate, heldRate = hold,
        autoplay = play, resumePosition = play == true ? resume : 0, leanPage = settings.LeanPage
    };

    public async Task<string> CommandAsync(string action, object? value = null)
    {
        if (disposed || Core is not { } core || !WebSession.Allowed(core.Source, false)) return "null";
        if (action is "seek" or "jump")
        {
            if (expectNavigation || loadPending || loadFailed || Current is not { Ready: >= 2, Duration: > 0 })
            {
                Notice?.Invoke("视频还没准备好。");
                return "null";
            }
            resume = 0;
        }
        try { return await core.ExecuteScriptAsync($"window.__gifaPlayback?.({JsonSerializer.Serialize(action)}, {JsonSerializer.Serialize(value, Json)})"); }
        catch when (disposed || expectNavigation) { return "null"; }
    }

    public Task ApplyPreferencesAsync()
    {
        if (disposed) return Task.CompletedTask;
        chrome.PaintPreferences(settings.Rate, hold, settings.Muted || settings.Volume == 0);
        return CommandAsync("preferences", Preferences());
    }
    public Task ApplyPageRenderingAsync() => CommandAsync("leanPage", settings.LeanPage);

    public async Task HoldAsync(double? rate)
    {
        hold = rate is null ? null : Math.Clamp(rate.Value, .25, 3);
        await ApplyPreferencesAsync();
    }

    public async Task ToggleImmersionAsync()
    {
        if (!window.Immersive && !CanRecoverInput) { Notice?.Invoke("恢复交互的快捷键不可用，无法进入沉浸模式。"); return; }
        var next = !window.Immersive;
        window.SetImmersion(next, aspect);
        if (!ApplyFrame() && next) { window.SetImmersion(false, aspect); ApplyFrame(); return; }
        UpdateFade();
        await CommandAsync("compact", window.Immersive);
        PresentationChanged?.Invoke();
    }

    public void ToggleVisible() { if (window.Visible) window.Hide(); else window.Show(); }
    public void Show() => window.Show();
    public void TogglePass()
    {
        if (window.Immersive || !CanRecoverInput) return;
        pass = !pass;
        if (!ApplyFrame()) { pass = !pass; ApplyFrame(); }
        PresentationChanged?.Invoke();
    }
    public void ToggleOpacity() { translucent = !translucent; ApplyFrame(); }

    public void ApplyWindowSettings()
    {
        window.SetPinned(settings.Pinned);
        UpdateFade();
        ApplyFrame();
    }

    private bool ApplyFrame()
    {
        var opacity = dimmed ? .1 : translucent ? Math.Min(settings.Opacity, .65) : settings.Opacity;
        if (window.SetPresentation(pass || window.Immersive, opacity))
        {
            if (window.PassThrough) chrome.CloseTransientInputs();
            return true;
        }
        Notice?.Invoke("系统未能启用穿透或透明度。");
        return false;
    }

    private void GeometryChanged()
    {
        if (disposed) return;
        UpdateBrowserVisibility(updateBounds: true);
        PresentationChanged?.Invoke();
    }

    private void UpdateBrowserVisibility(bool updateBounds = false)
    {
        var showMedia = window.Visible && (loadPending || !chrome.StageVisible);
        if (controller is { } active)
        {
            try
            {
                if (active.IsVisible != showMedia) active.IsVisible = showMedia;
                if (updateBounds)
                {
                    var content = window.ContentBounds;
                    if (content.Width > 0 && content.Height > 0 && active.Bounds != content) active.Bounds = content;
                    active.NotifyParentWindowPositionChanged();
                }
            }
            catch (InvalidOperationException error) when (error.InnerException is COMException { HResult: unchecked((int)0x8007139F) })
            {
                ReleaseBrowser();
                initialization = null;
                StartupLog.Write("WebView2 播放控件已关闭", error);
                ShowLoadFailure("播放页进程已退出，请重试。");
            }
        }
        chrome.Layout(window.ChromeBounds, allowStatusCover: !loadPending || !documentReady);
    }

    private void UpdateFade()
    {
        if (window.Visible) fade.Start();
        else fade.Stop();
        if (dimmed && (!window.Immersive || !window.Visible || !settings.HoverFade)) { dimmed = false; ApplyFrame(); }
    }

    private async void OnVisibility()
    {
        if (disposed) return;
        try
        {
            UpdateBrowserVisibility();
            UpdateFade();
            await CommandAsync("subtitles", settings.EnableSubtitle && window.Visible);
        }
        catch (Exception error) { if (!disposed) Notice?.Invoke(error.Message); }
        if (!disposed) PresentationChanged?.Invoke();
    }

    public void Dispose() => window.Dispose();

    private void ReleaseBrowser()
    {
        var active = controller;
        controller = null;
        if (active is null) return;
        try
        {
            if (active.CoreWebView2 is { } core)
            {
                core.NavigationStarting -= OnNavigation;
                core.NavigationCompleted -= OnNavigationCompleted;
                core.WebMessageReceived -= Receive;
                core.ProcessFailed -= OnProcessFailed;
            }
        }
        catch (Exception error) { Trace.TraceWarning(error.Message); }
        try { active.Close(); }
        catch (Exception error) { Trace.TraceWarning(error.Message); }
    }

    private void Release()
    {
        if (disposed) return;
        disposed = true;
        fade.Stop();
        loadTimeout.Stop();
        ReleaseBrowser();
        try { chrome.Dispose(); }
        finally { Closed?.Invoke(); }
    }
}
