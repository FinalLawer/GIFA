using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Gifa.Core;
using Gifa.Playback;
using Gifa.Routes;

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
    private readonly ArrowTracker arrowTracker = new();
    private readonly ViewTracker viewTracker = new();
    private readonly BearingPreferences preferences;
    private readonly BearingTimeline timeline = new();
    private BrowserPlayer? player;
    private VideoSample? sample;
    private BiliVideo? video;
    private BearingMarker? marker;
    private MarkerPlacementEditor? placementEditor;
    internal bool IsPlacingMarker => placementEditor is not null;
    internal GuidePositionLayer GuidePosition { get; }
    private BearingReading? arrow, view;
    private long nextScan, retryAfter, generation;
    private long arrowMissAt, viewMissAt;
    private int previewEpoch;
    private bool eligible, scanning, arrowEnabled, viewEnabled, markerFailed, disposed;
    private string? readNotice;

    internal BearingLayer(string dataFolder, AppSettings settings, Action save, Action<string> status)
    {
        this.settings = settings;
        this.save = save;
        this.status = status;
        preferences = new BearingPreferences(dataFolder, status);
        GuidePosition = new GuidePositionLayer(dataFolder, settings);
        scheduler.Tick += (_, _) => { scheduler.Stop(); ConsiderScan(); };
        release.Tick += (_, _) => { release.Stop(); CloseMarker(); };
        expiry.Tick += (_, _) => ExpireMissing();
    }

    internal FrameworkElement SettingsPanel() => new BearingSettingsPanel(this, settings, preferences);
    internal IReadOnlyList<(string Id, string Name)> LayoutOptions => preferences.Presets.Select(preset => (preset.Id, preset.Name)).ToArray();
    internal string ActiveLayoutId => preferences.Active.Id;
    internal event Action? LayoutChanged;

    internal void Update(BrowserPlayer? player, VideoSample? sample)
    {
        if (disposed) return;
        var currentVideo = player?.Video;
        var currentEligible = player is { Visible: true } source && source.Handle != IntPtr.Zero && currentVideo is not null &&
            sample is { Width: > 0, Height: > 0, Ready: >= 2, Seeking: false };
        var changedMedia = !ReferenceEquals(player, this.player) || currentVideo != video || currentEligible != eligible ||
            sample?.Url != this.sample?.Url || sample?.Width != this.sample?.Width || sample?.Height != this.sample?.Height ||
            sample?.MediaRevision != this.sample?.MediaRevision || sample?.MediaMatchesPart != this.sample?.MediaMatchesPart ||
            sample is not null && !ReferenceEquals(sample, this.sample) &&
            (sample.Kind is "seeked" or "loadeddata" or "media" or "navigation" ||
            this.sample is { } before && (sample.Position < before.Position - .15 || sample.Position > before.Position + 4));
        var changedPlayback = sample?.Playing != this.sample?.Playing || sample?.Ended != this.sample?.Ended;
        (this.player, this.sample, video, eligible) = (player, sample, currentVideo, currentEligible);
        var changedArrow = settings.EnableBearing != arrowEnabled;
        var changedView = settings.EnableViewBearing != viewEnabled;
        (arrowEnabled, viewEnabled) = (settings.EnableBearing, settings.EnableViewBearing);
        if (changedArrow || changedView || changedMedia || changedPlayback)
        {
            InvalidateScan();
            if (changedArrow || changedMedia) { arrowTracker.Reset(); arrow = null; arrowMissAt = 0; }
            if (changedView || changedMedia) { viewTracker.Reset(); view = null; viewMissAt = 0; }
            if (changedArrow || changedView) markerFailed = false;
        }
        GuidePosition.Update(player, sample, preferences.Active.Roi, changedMedia);
        if (arrowMissAt == 0 && viewMissAt == 0) expiry.Stop();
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
        if (!AnyMapOverlay) return (null, current.Width, current.Height, FrameArea.Entire);
        var requested = zoom is { } roi ? FrameArea.Around(roi, current.Width, current.Height, view) : FrameArea.Entire;
        if (requested is not { } area) return default;
        var context = source.Video;
        var pixels = await ReadAsync(source, area);
        if (disposed || !ReferenceEquals(source, player) || !source.Visible || source.Video != context ||
            sample is not { Seeking: false } latest || latest.Width != current.Width || latest.Height != current.Height ||
            !AnyMapOverlay) return default;
        return (pixels, current.Width, current.Height, area);
    }

    private bool AnyMapOverlay => settings.EnableBearing || settings.EnableViewBearing || settings.EnableFutureRoute;

    internal void ResizeMarker(int radius, bool persist)
    {
        if (disposed || IsPlacingMarker) return;
        var placement = preferences.Placement with { Radius = radius };
        if (!placement.Valid) return;
        preferences.Placement = placement;
        ShowMarker();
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
            scheduler.Stop();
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

    private void InvalidateScan()
    {
        generation++;
        previewEpoch = 0;
        timeline.Clear();
        retryAfter = 0;
        readNotice = null;
        scheduler.Stop();
    }

    private void ResetLayout()
    {
        InvalidateScan();
        GuidePosition.Update(player, sample, preferences.Active.Roi, reset: true);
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
        if (narrow is null && wide is null)
        {
            ReportReadNotice("小地图圆心太靠近视频边缘，无法取样。");
            return;
        }
        // A new batch is scheduled only after both the bridge and recognition finish. No queued frames.
        (scanning, nextScan) = (true, now + ScanInterval);
        _ = ScanAsync(source, media, generation, narrow, wide);
    }

    private async Task ScanAsync(BrowserPlayer source, VideoSample media, long stamp, FrameArea? narrow, FrameArea? wide)
    {
        try
        {
            var separate = narrow is not null && wide is { } coneArea && narrow != coneArea;
            var areas = (narrow ?? wide) is { } first
                ? separate ? new[] { first.Request, wide!.Value.Request } : new[] { first.Request }
                : [];
            var result = await ReadBridgeAsync(source, "frameBatch", new
            {
                generation = stamp, media.Url, media.Width, media.Height, areas,
                epoch = previewEpoch, coverage = timeline.Coverage(), dense = timeline.Dense
            });
            if (result == "null" || !Current(source, stamp)) return;
            var batch = result.Length < 1024 ? AnalyzeBatch(result, separate, narrow, wide)
                : await Task.Run(() => AnalyzeBatch(result, separate, narrow, wide));
            if (!Current(source, stamp)) return;

            if (batch.Epoch != previewEpoch)
            {
                timeline.Clear();
                previewEpoch = batch.Epoch;
            }
            timeline.Trim(batch.Position);
            if (previewEpoch != 0 && batch.Ahead is { } ahead) timeline.Add(batch.Position, batch.AheadTime, ahead);
            if (batch.Unreadable && areas.Length > 0)
            {
                retryAfter = Environment.TickCount64 + UnreadableRetryInterval;
                ReportReadNotice("视频像素暂不可读，方位标记已暂停。");
                ApplyReadings(null, default);
            }
            else if (batch.Live is { } live || (batch.Cached && timeline.TryRead(batch.Position, out live)))
            {
                retryAfter = 0;
                ReportReadNotice(null);
                ApplyReadings(live.Arrow, live.Cone);
            }
        }
        finally
        {
            scanning = false;
            ConsiderScan();
        }
    }

    private readonly record struct FrameScan(double Position, int Epoch, bool Cached, bool Unreadable,
        BearingDetection? Live = null, double AheadTime = 0, BearingDetection? Ahead = null);

    private FrameScan AnalyzeBatch(string result, bool separate, FrameArea? narrow, FrameArea? wide)
    {
        FrameScan unreadable = new(0, 0, false, true);
        if (result.Length > BearingFrame.MaxScanLength) return unreadable;
        if (result.StartsWith('"'))
            return BearingFrame.DecodePixels(result, separate ? 2 : 1) is { } pixels
                ? new(0, 0, false, false, RecognizePixels(pixels, separate, narrow, wide))
                : unreadable;
        try
        {
            using var json = JsonDocument.Parse(result);
            var root = json.RootElement;
            if (!TryTime(root, "position", out var position) ||
                !root.TryGetProperty("epoch", out var identity) ||
                identity.ValueKind != JsonValueKind.Number || !identity.TryGetInt32(out var epoch) || epoch < 0)
                return unreadable;

            var cached = root.TryGetProperty("cached", out var hit) && hit.ValueKind == JsonValueKind.True;
            var live = root.TryGetProperty("live", out var current) && (narrow ?? wide) is not null
                ? AnalyzePixels(current, separate, narrow, wide) : null;
            var failedRead = current.ValueKind is JsonValueKind.False || current.ValueKind == JsonValueKind.String && live is null;
            if (!root.TryGetProperty("ahead", out var ahead) || !TryTime(ahead, "time", out var time) ||
                time <= position || time > position + 4.1 || !ahead.TryGetProperty("pixels", out var futurePixels))
                return new(position, epoch, cached, failedRead, live);
            return new(position, epoch, cached, failedRead, live, time, AnalyzePixels(futurePixels, separate, narrow, wide));
        }
        catch (JsonException) { return unreadable; }
    }

    private static bool TryTime(JsonElement value, string name, out double time)
    {
        time = 0;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out time) && double.IsFinite(time) && time >= 0;
    }

    private BearingDetection? AnalyzePixels(JsonElement value, bool separate, FrameArea? narrow, FrameArea? wide) =>
        value.ValueKind == JsonValueKind.String &&
        BearingFrame.DecodeEncoded(value.GetString(), separate ? 2 : 1) is { } pixels
            ? RecognizePixels(pixels, separate, narrow, wide) : null;

    private BearingDetection RecognizePixels(byte[] pixels, bool separate, FrameArea? narrow, FrameArea? wide)
    {
        var edge = BearingFrame.Edge;
        var arrowResult = narrow is { } small ? arrowRecognizer.Recognize(new RgbaSquare(pixels, edge), small.SourceEdge) : default;
        var coneResult = wide is { } large ? coneRecognizer.Recognize(
            new RgbaSquare(pixels, edge, edge * 4, separate ? BearingFrame.Bytes : 0), large.SourceEdge) : default;
        return new(arrowResult.Reading, coneResult);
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
        (arrowEnabled || viewEnabled) &&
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
        if (arrowMissAt != 0 || viewMissAt != 0) expiry.Start();
        else expiry.Stop();
        ShowMarker();
    }

    private void ExpireMissing()
    {
        var now = Environment.TickCount64;
        var changed = false;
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
        if (arrowMissAt == 0 && viewMissAt == 0) expiry.Stop();
        if (changed) ShowMarker();
    }

    private void ShowMarker()
    {
        if (disposed) return;
        if (IsPlacingMarker || !eligible || player is not { Visible: true } source || sample is not { } media || source.Video != video ||
            !(arrowEnabled && arrow is not null || viewEnabled && view is not null))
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
            marker.Draw(preferences.Placement, arrowEnabled ? arrow : null, viewEnabled ? view : null, animate: Playing(source, media));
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
        GuidePosition.Dispose();
        CloseMarker();
        player = null;
        sample = null;
    }
}
