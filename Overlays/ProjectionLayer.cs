using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;
using Gifa.Core;
using Gifa.Playback;

namespace Gifa.Overlays;

internal sealed class ProjectionLayer : IDisposable
{
    private readonly AppSettings settings;
    private readonly Action save;
    private readonly Action<string> status;
    private readonly DispatcherTimer timer;
    private readonly DanmakuSource source = new();
    private readonly DanmakuTrack track = new();
    private readonly ProjectionClock clock = new();
    private BrowserPlayer? player;
    private BrowserPlayer? cueBridge;
    private BiliVideo? selected;
    private BiliVideo? current;
    private BiliVideo? offeredVideo;
    private VideoSample? offeredSample;
    private VideoSample? lastSample;
    private long offeredAt;
    private string? selectedAlias;
    private string subtitle = string.Empty;
    private string paintedSubtitle = string.Empty;
    private ProjectionArea? monitor;
    private ProjectionArea? danmakuStrip;
    private DanmakuCompositionWindow? compositionWindow;
    private ProjectionWindow? danmakuWindow;
    private ProjectionWindow? subtitleWindow;
    private CancellationTokenSource? request;
    private long selectedCid;
    private bool fetched;
    private bool fetchFailed;
    private bool projectingDanmaku;
    private bool compositionFailed;
    private bool danmakuWindowFailed;
    private bool subtitleWindowFailed;
    private bool disposed;
    private bool renderingFallback;
    private TimeSpan? lastRenderingTime;
    private long wakeAt;

    internal ProjectionLayer(AppSettings settings, Action save, Action<string> status)
    {
        this.settings = settings;
        this.save = save;
        this.status = status;
        timer = new DispatcherTimer(DispatcherPriority.Render);
        timer.Tick += Tick;
    }

    internal FrameworkElement SettingsPanel()
    {
        var panel = new StackPanel();
        var danmakuRow = UI.SettingsRows.SwitchRow("全屏弹幕投影",
            UI.SettingsRows.Text("在浮窗所在屏幕显示 B 站弹幕，跟随播放进度。", muted: true, size: 12), out var danmaku);
        danmaku.IsChecked = settings.EnableDanmaku;
        var coverage = SliderRow("弹幕覆盖高度", AppSettings.MinimumDanmakuCoverage, AppSettings.MaximumDanmakuCoverage,
            AppSettings.NormalizeDanmakuCoverage(settings.DanmakuCoverage), .01, value => settings.DanmakuCoverage = value,
            "从屏幕顶部计算；覆盖越高，可用行数越多。");
        var opacity = SliderRow("弹幕不透明度", .1, 1, Clamp(settings.DanmakuOpacity, .1, 1, .8), .05,
            value => settings.DanmakuOpacity = value);
        var scale = SliderRow("弹幕字号", .5, 2, Clamp(settings.DanmakuScale, .5, 2, 1), .1,
            value => settings.DanmakuScale = value);
        var speed = SliderRow("弹幕滚动速度", AppSettings.MinimumDanmakuSpeed, AppSettings.MaximumDanmakuSpeed,
            Clamp(settings.DanmakuSpeed, AppSettings.MinimumDanmakuSpeed, AppSettings.MaximumDanmakuSpeed, 1), .05,
            value => settings.DanmakuSpeed = value);
        speed.ToolTip = "只调整全屏投影弹幕的滚动速度，不改变视频倍速。100% 为默认速度。";
        var captionsRow = UI.SettingsRows.SwitchRow("底部字幕",
            UI.SettingsRows.Text("在浮窗所在屏幕的底部显示 B 站 CC 字幕。视频无字幕或字幕尚未解锁时不显示。", muted: true, size: 12), out var captions);
        captions.IsChecked = settings.EnableSubtitle;
        captions.ToolTip = "有可用字幕且网页字幕关闭时会尝试开启。可在 B 站播放器中选择语言；关闭投影不会关闭网页字幕。";
        coverage.IsEnabled = opacity.IsEnabled = scale.IsEnabled = speed.IsEnabled = settings.EnableDanmaku;
        danmaku.Checked += (_, _) => SetDanmaku(true);
        danmaku.Unchecked += (_, _) => SetDanmaku(false);
        captions.Checked += (_, _) => SetSubtitle(true);
        captions.Unchecked += (_, _) => SetSubtitle(false);
        panel.Children.Add(danmakuRow);
        panel.Children.Add(coverage);
        panel.Children.Add(opacity);
        panel.Children.Add(scale);
        panel.Children.Add(speed);
        panel.Children.Add(captionsRow);
        return panel;

        void SetDanmaku(bool enabled)
        {
            settings.EnableDanmaku = enabled;
            coverage.IsEnabled = opacity.IsEnabled = scale.IsEnabled = speed.IsEnabled = enabled;
            PreferencesChanged();
        }

        void SetSubtitle(bool enabled)
        {
            settings.EnableSubtitle = enabled;
            PreferencesChanged();
        }
    }

    private FrameworkElement SliderRow(string title, double min, double max, double value, double step, Action<double> assign, string? subtitle = null)
    {
        var row = new DockPanel { Width = 340 };
        var currentValue = new TextBlock { Text = $"{value:P0}", Width = 46, TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        currentValue.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = value, SmallChange = step, LargeChange = step * 2,
            TickFrequency = step, IsSnapToTickEnabled = true, MinWidth = 70
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, title);
        DockPanel.SetDock(currentValue, Dock.Right);
        row.Children.Add(currentValue);
        row.Children.Add(slider);
        slider.ValueChanged += (_, args) =>
        {
            assign(args.NewValue);
            currentValue.Text = $"{args.NewValue:P0}";
            PreferencesChanged();
        };
        var line = UI.SettingsRows.Row(title, row, subtitle);
        slider.SetBinding(UIElement.IsEnabledProperty, new System.Windows.Data.Binding(nameof(UIElement.IsEnabled)) { Source = row });
        return line;
    }

    private void PreferencesChanged()
    {
        if (disposed) return;
        save();
        Refresh();
    }

    internal void Select(BiliVideo video, BiliMetadata? metadata)
    {
        if (disposed || metadata is null && MatchesSelection(video)) return;
        selected = video;
        selectedAlias = null;
        var cid = 0L;
        if (metadata is not null && (video.Id == metadata.Id || video.Id == metadata.AvAlias))
        {
            selectedAlias = video.Id == metadata.Id ? metadata.AvAlias : metadata.Id;
            cid = Math.Max(0, metadata.Parts.FirstOrDefault(part => part.Number == video.Part)?.Cid ?? 0);
        }
        if (selectedCid != cid)
        {
            StopDanmaku();
            selectedCid = cid;
            track.SetItems([]);
            fetched = false;
        }
        Refresh();
    }

    internal void Update(BrowserPlayer? player, VideoSample? sample)
    {
        if (disposed) return;
        if (!ReferenceEquals(this.player, player))
        {
            ResetPlayback();
            this.player = player;
            current = null;
        }
        var video = player?.Video;
        if (offeredVideo != video || !ReferenceEquals(offeredSample, sample))
        {
            offeredVideo = video;
            offeredSample = sample;
            offeredAt = Stopwatch.GetTimestamp();
        }
        Refresh();
    }

    private bool MatchesSelection(BiliVideo video) =>
        selected is { } choice && choice.Part == video.Part && (choice.Id == video.Id || selectedAlias == video.Id);

    private void Refresh()
    {
        var danmaku = settings.EnableDanmaku && selectedCid > 0;
        var captions = settings.EnableSubtitle;
        if ((!danmaku && !captions) || player?.Video is not { } actual || !player.Visible)
        {
            SyncCueBridge(null);
            if (current is not null) ResetPlayback();
            current = null;
            return;
        }
        if (current != actual)
        {
            ResetPlayback();
            current = actual;
        }
        var area = ProjectionWindow.MonitorArea(player.Handle);
        if (monitor != area)
        {
            if (projectingDanmaku) StopDanmakuWindow();
            StopSubtitleWindow();
            monitor = area;
        }
        SyncCueBridge(captions && area is not null ? player : null);
        if (area is not { } projection)
        {
            StopDanmaku();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var sample = offeredVideo == actual ? offeredSample : null;
        if (!ReferenceEquals(sample, lastSample))
        {
            lastSample = sample;
            if (sample is null || sample.Seeking || !double.IsFinite(sample.Position) || sample.Position < 0)
            {
                clock.Clear();
                track.Reset();
                subtitle = string.Empty;
            }
            else
            {
                if (clock.Update(sample, offeredAt)) track.Reset();
                if (captions) subtitle = CleanSubtitle(sample.Subtitle);
            }
        }

        if (danmaku && MatchesSelection(actual))
        {
            projectingDanmaku = true;
            BeginRequest();
            var strip = projection.TopStrip(settings.DanmakuCoverage);
            danmakuStrip = strip;
            track.SetLayout(projection, strip, Clamp(settings.DanmakuScale, .5, 2, 1));
            RenderDanmaku(now, strip);
        }
        else StopDanmaku();
        // The full-screen video already displays DOM captions and native cues on this monitor.
        if (captions && !player.DualScreen) RenderSubtitle(projection.BottomStrip());
        else if (captions) StopSubtitleWindow();
        else
        {
            subtitle = string.Empty;
            StopSubtitleWindow();
        }
    }

    private void BeginRequest()
    {
        if (fetched || fetchFailed || request is not null) return;
        var pending = new CancellationTokenSource();
        request = pending;
        _ = ReceiveDanmakuAsync(selectedCid, pending);
    }

    private async Task ReceiveDanmakuAsync(long cid, CancellationTokenSource pending)
    {
        try
        {
            var items = await source.LoadAsync(cid, pending.Token);
            if (request != pending) return;
            fetched = true;
            track.SetItems(items);
            Refresh();
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or XmlException)
        {
            if (request != pending) return;
            fetchFailed = true;
            status("弹幕加载失败。可重新开启弹幕投影后重试。");
        }
        finally
        {
            if (request == pending) request = null;
            pending.Dispose();
        }
    }

    private void SyncCueBridge(BrowserPlayer? active)
    {
        if (ReferenceEquals(cueBridge, active)) return;
        var previous = cueBridge;
        cueBridge = active;
        if (previous is not null) _ = SetCueBridgeAsync(previous, false);
        if (active is not null) _ = SetCueBridgeAsync(active, true);
    }

    private async Task SetCueBridgeAsync(BrowserPlayer target, bool enabled)
    {
        try { await target.CommandAsync("subtitles", enabled); }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            if (!disposed && enabled && ReferenceEquals(cueBridge, target)) status("无法读取网页字幕。");
        }
    }

    private void RenderSubtitle(ProjectionArea strip)
    {
        if (subtitleWindowFailed || subtitle == paintedSubtitle) return;
        try
        {
            if (subtitle.Length == 0) subtitleWindow?.Hide();
            else
            {
                subtitleWindow ??= new ProjectionWindow(strip, "GIFA 底部字幕");
                ProjectionText.DrawSubtitle(subtitleWindow.Visual, strip, subtitle);
                subtitleWindow.Show();
            }
            paintedSubtitle = subtitle;
        }
        catch (Exception error) when (IsDrawingFailure(error))
        {
            StopSubtitleWindow();
            subtitleWindowFailed = true;
            status("无法显示底部字幕投影。");
        }
    }

    private void Tick(object? sender, EventArgs args)
    {
        timer.Stop();
        UpdateDanmaku();
    }

    private void OnRendering(object? sender, EventArgs args)
    {
        if (args is not RenderingEventArgs frame || lastRenderingTime == frame.RenderingTime) return;
        lastRenderingTime = frame.RenderingTime;
        UpdateDanmaku();
    }

    private void UpdateDanmaku()
    {
        if (disposed || !projectingDanmaku) return;
        if (!settings.EnableDanmaku || player?.Visible != true || player.Video != current)
        {
            Refresh();
            return;
        }
        if (danmakuStrip is { } strip) RenderDanmaku(Stopwatch.GetTimestamp(), strip);
    }

    private void RenderDanmaku(long now, ProjectionArea strip)
    {
        if (danmakuWindowFailed) return;
        try
        {
            var hasTime = track.HasItems && clock.HasTime;
            var frame = hasTime ? clock.At(now) : default;
            if (hasTime)
            {
                track.SetSpeedFactor(Clamp(settings.DanmakuSpeed, AppSettings.MinimumDanmakuSpeed, AppSettings.MaximumDanmakuSpeed, 1), frame.Time);
                track.Advance(frame.Time);
            }
            var active = hasTime && track.HasActive;
            PresentDanmaku(now, strip, frame, active);

            var fallbackMotion = active && danmakuWindow is not null && frame.Remaining > 0;
            SetFallbackRendering(fallbackMotion);
            // Native motion needs a UI wake only to add/expire comments, never to position pixels.
            if (hasTime && !fallbackMotion)
            {
                if (track.NextTime <= frame.Time)
                {
                    Schedule(now, .008); // Continue a time-budgeted batch, even if paused.
                    return;
                }
                if (frame.Remaining > 0)
                {
                    var delay = (track.NextChangeTime() - frame.Time) / frame.Rate;
                    if (delay <= frame.Remaining)
                    {
                        Schedule(now, delay);
                        return;
                    }
                }
            }
            timer.Stop();
        }
        catch (Exception error) when (IsDrawingFailure(error))
        {
            StopDanmakuWindow();
            danmakuWindowFailed = true;
            status("无法显示全屏弹幕投影。");
        }
    }

    private void PresentDanmaku(long now, ProjectionArea strip, ProjectionClock.Frame frame, bool active)
    {
        var opacity = Clamp(settings.DanmakuOpacity, .1, 1, .8);
        if (!compositionFailed)
        {
            try
            {
                if (active)
                {
                    compositionWindow ??= new DanmakuCompositionWindow(strip);
                    compositionWindow.Render(strip, track, frame, now, clock.Revision, opacity);
                }
                else compositionWindow?.Hide();
                return;
            }
            catch (Exception error) when (IsDrawingFailure(error) || error is DllNotFoundException or EntryPointNotFoundException or InvalidCastException)
            {
                Trace.WriteLine($"Danmaku DirectComposition unavailable: {error}");
                compositionWindow?.Dispose();
                compositionWindow = null;
                compositionFailed = true;
            }
        }
        if (active)
        {
            danmakuWindow ??= new ProjectionWindow(strip, "GIFA 弹幕投影");
            danmakuWindow.SetArea(strip);
            danmakuWindow.RenderDanmaku(track, frame.Time, opacity);
        }
        else danmakuWindow?.Hide();
    }

    private void SetFallbackRendering(bool enabled)
    {
        if (renderingFallback == enabled) return;
        renderingFallback = enabled;
        lastRenderingTime = null;
        if (enabled) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
    }

    private void Schedule(long now, double delay)
    {
        var due = now + (long)Math.Ceiling(delay * Stopwatch.Frequency);
        if (timer.IsEnabled && wakeAt <= due) return;
        timer.Stop();
        wakeAt = due;
        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due).TotalMilliseconds;
        timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(remaining)));
        timer.Start();
    }

    private void ResetPlayback()
    {
        StopDanmaku();
        StopSubtitleWindow();
        clock.Clear();
        subtitle = string.Empty;
        lastSample = null;
        monitor = null;
    }

    private void StopDanmaku()
    {
        if (request is { } pending)
        {
            request = null;
            pending.Cancel();
        }
        fetchFailed = false;
        if (!projectingDanmaku) return;
        projectingDanmaku = false;
        StopDanmakuWindow();
    }

    private void StopDanmakuWindow()
    {
        danmakuStrip = null;
        timer.Stop();
        SetFallbackRendering(false);
        compositionWindow?.Dispose();
        compositionWindow = null;
        danmakuWindow?.Dispose();
        danmakuWindow = null;
        compositionFailed = false;
        danmakuWindowFailed = false;
        track.Release();
    }

    private void StopSubtitleWindow()
    {
        subtitleWindow?.Dispose();
        subtitleWindow = null;
        subtitleWindowFailed = false;
        paintedSubtitle = string.Empty;
    }

    private static bool IsDrawingFailure(Exception error) => error is Win32Exception or COMException or InvalidOperationException;

    private static double Clamp(double value, double min, double max, double defaultValue) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : defaultValue;

    private static string CleanSubtitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var size = Math.Min(500, text.Length);
        if (char.IsHighSurrogate(text[size - 1])) size--;
        return text[..size].Replace("\r\n", "\n").Replace('\r', '\n').Trim();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SyncCueBridge(null);
        ResetPlayback();
        track.SetItems([]);
        timer.Tick -= Tick;
        source.Dispose();
        player = null;
        current = null;
    }
}

internal sealed class ProjectionClock
{
    private const double FreshSeconds = 1.5;
    private long stamp;
    private double position;
    private double reportedPosition;
    private double duration;
    private double rate;
    private bool waiting;

    internal bool HasTime { get; private set; }
    internal int Revision { get; private set; }

    internal void Clear()
    {
        HasTime = false;
        waiting = false;
        Revision++;
    }

    internal bool Update(VideoSample sample, long now)
    {
        var nominalRate = double.IsFinite(sample.Rate) ? Math.Clamp(sample.Rate, .25, 3) : 1;
        var previous = HasTime ? At(now) : default;
        var playing = sample.Playing && !sample.Ended && !sample.Seeking;
        var explicitSeek = sample.Kind is "seeked" or "navigation" or "media";
        waiting = sample.Kind == "waiting" || waiting && playing && !explicitSeek && sample.Kind != "playing" &&
            sample.Position <= reportedPosition + .005;
        playing &= !waiting;
        var error = sample.Position - previous.Time;
        var seek = !HasTime || explicitSeek || Math.Abs(error) > (playing || previous.Rate > 0 ? Math.Max(.75, nominalRate * .75) : .08);
        var smooth = playing && !seek && previous.Remaining > 0;
        var correction = smooth ? Math.Clamp(error / 1.2, -nominalRate * .15, nominalRate * .15) : 0;
        position = smooth ? previous.Time : sample.Position;
        reportedPosition = sample.Position;
        duration = double.IsFinite(sample.Duration) && sample.Duration > 0 ? sample.Duration : double.PositiveInfinity;
        rate = playing ? nominalRate + correction : 0;
        stamp = now;
        HasTime = true;
        Revision++;
        return seek;
    }

    internal Frame At(long now)
    {
        var elapsed = Math.Clamp(Stopwatch.GetElapsedTime(stamp, now).TotalSeconds, 0, FreshSeconds);
        var time = Math.Min(duration, position + elapsed * rate);
        var remaining = rate > 0 ? Math.Min(FreshSeconds - elapsed, (duration - time) / rate) : 0;
        return new Frame(time, rate, remaining);
    }

    internal readonly record struct Frame(double Time, double Rate, double Remaining);
}
