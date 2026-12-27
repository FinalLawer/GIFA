using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Gifa.Core;
using Gifa.Playback;

namespace Gifa.Bearing;

internal sealed class BearingLayer : IDisposable
{
    private const int ScanInterval = 80;
    private const int UnreadableRetryInterval = 500;
    private readonly AppSettings settings;
    private readonly Action save;
    private readonly Action<string> status;
    private readonly DispatcherTimer scheduler = new(DispatcherPriority.Background);
    private readonly DispatcherTimer release = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer expiry = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly ArrowRecognizer arrowRecognizer = new();
    private readonly ConeRecognizer coneRecognizer = new();
    private readonly MapMatcher matcher = new();
    private MapOffset? position;
    private long matchedAt;
    private bool positionEnabled;
    private readonly ArrowTracker arrowTracker = new();
    private readonly ViewTracker viewTracker = new();
    private readonly BearingPreferences preferences;
    private BrowserPlayer? player;
    private VideoSample? sample;
    private BiliVideo? video;
    private BearingMarker? marker;
    private MarkerPlacementEditor? placementEditor;
    internal bool IsPlacingMarker => placementEditor is not null;
    private BearingReading? arrow, view;
    private long nextScan, retryAfter, generation;
    private long arrowMissAt, viewMissAt;
    private bool eligible, scanning, arrowEnabled, viewEnabled, markerFailed, disposed;
    private string? readNotice;

    internal BearingLayer(string dataFolder, AppSettings settings, Action save, Action<string> status)
    {
        this.settings = settings;
        this.save = save;
        this.status = status;
        preferences = new BearingPreferences(dataFolder, status);
        scheduler.Tick += (_, _) => { scheduler.Stop(); ConsiderScan(); };
        release.Tick += (_, _) => { release.Stop(); CloseMarker(); };
        expiry.Tick += (_, _) => ExpireMissing();
    }

    internal FrameworkElement SettingsPanel() => new BearingSettingsPanel(this, settings, preferences);
    internal IReadOnlyList<(string Id, string Name)> LayoutOptions => preferences.Presets.Select(preset => (preset.Id, preset.Name)).ToArray();
    internal string ActiveLayoutId => preferences.Active.Id;
    internal event Action? LayoutChanged;
    private string? lastMatch;

    internal string PositionStatus
    {
        get
        {
            if (!settings.EnableMapPosition) return "黄点已关闭，箭头和绿弧可单独使用。";
            if (IsPlacingMarker || preferences.Placement.X is null) return "请先摆放圆环，锁定游戏小地图。";
            if (!eligible || player is null || sample is null) return "等待可见的视频画面。";
            if (markerFailed) return "无法显示标记窗口，请重新开启定位。";
            if (!Playing(player, sample)) return "未播放，黄点已隐藏。" + (lastMatch is null ? "" : " 上次取样：" + lastMatch);
            if (readNotice is not null) return readNotice;
            if (matchedAt == 0 || lastMatch is null) return "等待视频和游戏小地图取样。";
            if (Environment.TickCount64 - matchedAt > 700) return "等待新的视频帧。";
            return lastMatch;
        }
    }

    internal void Update(BrowserPlayer? player, VideoSample? sample)
    {
        if (disposed) return;
        var currentVideo = player?.Video;
        var currentEligible = player is { Visible: true } source && source.Handle != IntPtr.Zero && currentVideo is not null &&
            sample is { Width: > 0, Height: > 0, Ready: >= 2, Seeking: false };
        var changedMedia = !ReferenceEquals(player, this.player) || currentVideo != video || currentEligible != eligible ||
            sample?.Url != this.sample?.Url || sample?.Width != this.sample?.Width || sample?.Height != this.sample?.Height ||
            sample is not null && !ReferenceEquals(sample, this.sample) &&
            (sample.Kind is "seeked" or "loadeddata" or "media" or "navigation" ||
            this.sample is { } before && (sample.Position < before.Position - .15 || sample.Position > before.Position + 4));
        var changedPlayback = sample?.Playing != this.sample?.Playing || sample?.Ended != this.sample?.Ended;
        (this.player, this.sample, video, eligible) = (player, sample, currentVideo, currentEligible);
        var changedArrow = settings.EnableBearing != arrowEnabled;
        var changedView = settings.EnableViewBearing != viewEnabled;
        (arrowEnabled, viewEnabled) = (settings.EnableBearing, settings.EnableViewBearing);
        var changedPosition = settings.EnableMapPosition != positionEnabled;
        positionEnabled = settings.EnableMapPosition;
        if (changedArrow || changedView || changedPosition || changedMedia || changedPlayback)
        {
            InvalidateScan(keepLastMatch: changedPlayback && !changedMedia && !changedPosition && sample is { Playing: false });
            if (changedArrow || changedMedia) { arrowTracker.Reset(); arrow = null; arrowMissAt = 0; }
            if (changedView || changedMedia) { viewTracker.Reset(); view = null; viewMissAt = 0; }
            if (changedArrow || changedView || changedPosition) markerFailed = false;
        }
        if (arrowMissAt == 0 && viewMissAt == 0 && position is null) expiry.Stop();
        ShowMarker();
        ConsiderScan();
    }

    internal void OptionsChanged()
    {
        if (disposed) return;
        Update(player, sample);
        save();
    }

    internal void SetLayoutPickerVisible(bool visible)
    {
        if (disposed || settings.ShowBearingLayoutPicker == visible) return;
        settings.ShowBearingLayoutPicker = visible;
        save();
        LayoutChanged?.Invoke();
    }

    internal void UsePreset(string id)
    {
        if (disposed || !preferences.Select(id)) return;
        ResetLayout();
        LayoutChanged?.Invoke();
    }

    internal void PresetChanged(string message, bool reset)
    {
        if (disposed) return;
        if (reset) ResetLayout();
        Persist(message);
        LayoutChanged?.Invoke();
    }

    internal async Task<RgbaSquare?> RecognitionCropAsync()
    {
        var stamp = generation;
        if (settings.EnableMapPosition && !settings.EnableBearing && !settings.EnableViewBearing)
        {
            if (player is not { Visible: true } source || sample is not { Seeking: false } media ||
                preferences.PositionArea(media.Width, media.Height) is not { } area) return null;
            var map = await ReadAsync(source, area);
            return generation == stamp ? map : null;
        }
        var useViewCrop = !settings.EnableBearing && settings.EnableViewBearing;
        var (frame, _, _, _) = await CaptureCalibrationFrameAsync(preferences.Active.Roi, useViewCrop);
        return generation == stamp ? frame : null;
    }

    internal Task<(RgbaSquare? Frame, int Width, int Height, FrameArea Area)> CalibrationFrameAsync(BearingRoi? zoom = null) =>
        CaptureCalibrationFrameAsync(zoom, view: false);

    private async Task<(RgbaSquare? Frame, int Width, int Height, FrameArea Area)> CaptureCalibrationFrameAsync(BearingRoi? zoom, bool view)
    {
        if (disposed || player is not { Visible: true } source || sample is not { Width: > 0, Height: > 0, Seeking: false } current)
            return default;
        if (!settings.EnableBearing && !settings.EnableViewBearing && !settings.EnableMapPosition) return (null, current.Width, current.Height, FrameArea.Entire);
        var requested = zoom is { } roi ? FrameArea.Around(roi, current.Width, current.Height, view) : FrameArea.Entire;
        if (requested is not { } area) return default;
        var context = source.Video;
        var pixels = await ReadAsync(source, area);
        if (disposed || !ReferenceEquals(source, player) || !source.Visible || source.Video != context ||
            sample is not { Seeking: false } latest || latest.Width != current.Width || latest.Height != current.Height ||
            !settings.EnableBearing && !settings.EnableViewBearing && !settings.EnableMapPosition) return default;
        return (pixels, current.Width, current.Height, area);
    }

    internal void ResizeMarker(int radius, bool persist)
    {
        if (disposed || IsPlacingMarker) return;
        var placement = preferences.Placement with { Radius = radius };
        if (!placement.Valid) return;
        if (positionEnabled) InvalidateScan();
        preferences.Placement = placement;
        ShowMarker();
        if (positionEnabled) ConsiderScan();
        if (persist) Persist("已保存标记大小。");
    }

    internal void PlaceMarker(Window launcher, Action finished)
    {
        if (disposed || IsPlacingMarker) return;
        var previousState = launcher.WindowState;
        var launcherClosed = false;
        var editor = new MarkerPlacementEditor(launcher, preferences.Placement);
        placementEditor = editor;
        void CloseWithLauncher(object? sender, EventArgs args)
        {
            launcherClosed = true;
            editor.Close();
        }
        launcher.Closed += CloseWithLauncher;
        editor.Closed += (_, _) =>
        {
            launcher.Closed -= CloseWithLauncher;
            placementEditor = null;
            if (disposed) return;
            if (!launcherClosed && launcher.IsVisible && launcher.WindowState == WindowState.Minimized)
                launcher.WindowState = previousState;
            if (editor.Locked)
            {
                preferences.Placement = editor.Placement;
                Persist("已锁定方位标记的位置和大小。");
            }
            ShowMarker();
            ConsiderScan();
            if (!launcherClosed) finished();
        };
        try
        {
            InvalidateScan();
            ShowMarker();
            launcher.WindowState = WindowState.Minimized;
            editor.ShowPlacement();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            editor.Close();
            status("无法摆放方位标记：" + error.Message);
        }
    }

    private void InvalidateScan(bool keepLastMatch = false)
    {
        if (!keepLastMatch) lastMatch = null;
        generation++;
        position = null;
        retryAfter = 0;
        readNotice = null;
        scheduler.Stop();
    }

    private void ResetLayout()
    {
        InvalidateScan();
        arrowTracker.Reset();
        viewTracker.Reset();
        (arrow, view, arrowMissAt, viewMissAt) = (null, null, 0, 0);
        expiry.Stop();
        ShowMarker();
        ConsiderScan();
    }

    private void Persist(string message)
    {
        try { preferences.Save(); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            status("方位设置保存失败：" + error.Message);
            return;
        }
        status(message);
    }

    private void ConsiderScan()
    {
        if (player is not { } source || sample is not { } media || !CanScan(source, media))
        {
            scheduler.Stop();
            return;
        }
        if (scanning) return;
        var now = Environment.TickCount64;
        var due = Math.Max(nextScan, retryAfter);
        if (now < due)
        {
            if (!scheduler.IsEnabled)
            {
                scheduler.Interval = TimeSpan.FromMilliseconds(due - now);
                scheduler.Start();
            }
            return;
        }
        scheduler.Stop();
        var roi = preferences.Active.Roi;
        var narrow = arrowEnabled ? FrameArea.Around(roi, media.Width, media.Height, view: false) : null;
        var wide = viewEnabled ? FrameArea.Around(roi, media.Width, media.Height, view: true) : null;
        var placement = preferences.Placement;
        var map = positionEnabled ? preferences.PositionArea(media.Width, media.Height) : null;
        if (positionEnabled && (placement.X is not int x || placement.Y is not int y ||
            MarkerDesktop.Locate(placement) != new Point(x, y)))
        {
            ReportReadNotice("请先摆放方位标记并锁定游戏小地图。");
            map = null;
        }
        else if (positionEnabled && map is null) ReportReadNotice("请调整视频小地图范围，确保圆心和半径在画面内。");
        if ((narrow ?? wide ?? map) is null)
        {
            if (!positionEnabled) ReportReadNotice("小地图圆心太靠近视频边缘，无法取样。");
            return;
        }
        // A new batch is scheduled only after both the bridge and recognition finish. No queued frames.
        (scanning, nextScan) = (true, now + ScanInterval);
        _ = ScanAsync(source, media, generation, narrow, wide, map, placement);
    }

    private async Task ScanAsync(BrowserPlayer source, VideoSample media, long stamp, FrameArea? narrow, FrameArea? wide, FrameArea? map, MarkerPlacement placement)
    {
        try
        {
            var crops = new[] { narrow, wide, map }.OfType<FrameArea>().Distinct().ToArray();
            var areas = crops.Select(crop => crop.Request).ToArray();
            var result = await ReadBridgeAsync(source, "frameBatch", new { generation = stamp, media.Url, media.Width, media.Height, areas });
            // A repeated/paused/unready frame is not a failed recognition and must not drive either tracker.
            if (result == "null" || !Current(source, stamp)) return;
            var (readable, facing, cone, offset, captured) = await Task.Run(() => AnalyzeBatch(result, crops, narrow, wide, map, placement));
            if (!Current(source, stamp)) return;
            retryAfter = readable ? 0 : Environment.TickCount64 + UnreadableRetryInterval;
            if (!readable || !positionEnabled || map is not null)
                ReportReadNotice(readable ? null : "视频像素暂不可读，方位标记已暂停。");
            if (map is not null)
            {
                lastMatch = !readable ? "无法读取视频。" :
                    !captured ? "游戏区域截图失败，请检查圆环是否跨屏。" :
                    matcher.Ambiguous ? "多个位置相似，暂不标点。" :
                    offset is null ? "未匹配到地形，请检查遮挡、圆心和范围。" :
                    $"已匹配，比例 {matcher.Scale:P0}，得分 {matcher.Confidence:F2}。";
            }
            position = offset;
            matchedAt = Environment.TickCount64;
            ApplyReadings(facing, cone);
        }
        finally
        {
            scanning = false;
            ConsiderScan();
        }
    }

    private (bool Readable, BearingReading? Arrow, ConeDetection Cone, MapOffset? Position, bool Captured) AnalyzeBatch(
        string result, FrameArea[] crops, FrameArea? narrow, FrameArea? wide, FrameArea? map, MarkerPlacement placement)
    {
        if (BearingFrame.DecodePixels(result, crops.Length) is not { } pixels) return default;
        RgbaSquare Frame(FrameArea area) => new(pixels, BearingFrame.Edge, BearingFrame.Edge * 4,
            Array.IndexOf(crops, area) * BearingFrame.Bytes);
        var game = map.HasValue ? GameMapCapture.Read(placement) : null;
        var arrowResult = narrow is { } small ? arrowRecognizer.Recognize(Frame(small), small.SourceEdge) : default;
        var coneResult = wide is { } large ? coneRecognizer.Recognize(Frame(large), large.SourceEdge) : default;
        var offset = map is { } videoMap && game is { } target ? matcher.Match(Frame(videoMap), target) : null;
        return (true, arrowResult.Reading, coneResult, offset, game.HasValue);
    }

    private void ReportReadNotice(string? message)
    {
        if (message is not null && message != readNotice) status(message);
        readNotice = message;
    }

    private static bool Playing(BrowserPlayer source, VideoSample media) => media is { Playing: true, Ended: false } &&
        source.Current is { Ready: >= 2, Playing: true, Ended: false, Seeking: false } live &&
        live.Url == media.Url && live.Width == media.Width && live.Height == media.Height;

    private bool CanScan(BrowserPlayer source, VideoSample media) => !disposed && eligible && !IsPlacingMarker &&
        (arrowEnabled || viewEnabled || positionEnabled) && positionEnabled == settings.EnableMapPosition &&
        arrowEnabled == settings.EnableBearing && viewEnabled == settings.EnableViewBearing &&
        source.Visible && source.Video == video && Playing(source, media);

    private bool Current(BrowserPlayer source, long stamp) => generation == stamp && ReferenceEquals(source, player) &&
        sample is { } media && CanScan(source, media);

    private static async Task<string> ReadBridgeAsync(BrowserPlayer source, string action, object request)
    {
        try { return await source.CommandAsync(action, request); }
        catch (Exception error) when (error is InvalidOperationException or COMException or OperationCanceledException) { return "false"; }
    }

    private static async Task<RgbaSquare?> ReadAsync(BrowserPlayer source, FrameArea area) =>
        BearingFrame.Decode(await ReadBridgeAsync(source, "frame", area.Request));

    private void ApplyReadings(BearingReading? facing, ConeDetection cone)
    {
        var now = Environment.TickCount64;
        if (arrowEnabled)
        {
            arrow = arrowTracker.Observe(facing, now);
            arrowMissAt = facing is null && arrow is not null ? arrowMissAt == 0 ? now : arrowMissAt : 0;
        }
        if (viewEnabled)
        {
            var mapPresent = facing is not null || cone.CyanFraction >= ConeRecognizer.MapCyanFraction;
            view = viewTracker.Observe(cone.Reading, now, mapPresent);
            viewMissAt = cone.Reading is null && view is not null ? viewMissAt == 0 ? now : viewMissAt : 0;
        }
        if (arrowMissAt != 0 || viewMissAt != 0 || position is not null) expiry.Start();
        else expiry.Stop();
        ShowMarker();
    }

    private void ExpireMissing()
    {
        var now = Environment.TickCount64;
        var changed = false;
        if (position is not null && now - matchedAt >= 500)
        {
            position = null;
            changed = true;
        }
        if (arrowMissAt != 0 && now - arrowMissAt >= 1000)
        {
            (arrowMissAt, arrow, changed) = (0, null, true);
            arrowTracker.Reset();
        }
        if (viewMissAt != 0 && now - viewMissAt >= 1200)
        {
            (viewMissAt, view, changed) = (0, null, true);
            viewTracker.Reset();
        }
        if (arrowMissAt == 0 && viewMissAt == 0 && position is null) expiry.Stop();
        if (changed) ShowMarker();
    }

    private void ShowMarker()
    {
        if (disposed) return;
        if (IsPlacingMarker || !eligible || player is not { Visible: true } source || sample is not { } media || source.Video != video ||
            !(arrowEnabled && arrow is not null || viewEnabled && view is not null || position is not null))
        {
            if (marker is null) return;
            if (marker.IsVisible) marker.HideMarker();
            if (!release.IsEnabled) release.Start();
            return;
        }
        if (markerFailed) return;
        release.Stop();
        try
        {
            marker ??= new BearingMarker();
            marker.Draw(preferences.Placement, arrowEnabled ? arrow : null, viewEnabled ? view : null, animate: Playing(source, media), position: position);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            markerFailed = true;
            CloseMarker();
            status("无法显示方位标记：" + error.Message);
        }
    }

    private void CloseMarker()
    {
        var window = marker;
        marker = null;
        window?.Close();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        generation++;
        scheduler.Stop();
        release.Stop();
        expiry.Stop();
        placementEditor?.Close();
        CloseMarker();
        player = null;
        sample = null;
    }
}
