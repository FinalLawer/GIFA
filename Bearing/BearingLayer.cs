using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Gifa.Core;
using Gifa.Playback;

namespace Gifa.Bearing;

internal sealed partial class BearingLayer : IDisposable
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
    private BrowserPlayer? player;
    private VideoSample? sample;
    private BiliVideo? video;
    private BearingMarker? marker;
    private MarkerPlacementEditor? placementEditor;
    internal bool IsPlacingMarker => placementEditor is not null;
    private BearingReading? arrow, view;
    private (BearingReading? Arrow, BearingReading? View) remote;
    internal bool LanHost { get; private set; }
    internal bool LanClient { get; private set; }
    private bool restoringLan;
    internal bool FollowAvailable => !disposed && !restoringLan && !LanHost && !LanClient;
    private long nextScan, retryAfter, generation;
    private long arrowMissAt, viewMissAt;
    private bool eligible, scanning, arrowEnabled, viewEnabled, markerFailed, disposed;
    private string? readNotice;

    internal BearingLayer(string dataFolder, AppSettings settings, Action save, Action<string> status, bool restoringLan = false)
    {
        this.settings = settings;
        this.save = save;
        this.status = status;
        this.restoringLan = restoringLan;
        preferences = new BearingPreferences(dataFolder, status);
        scheduler.Tick += (_, _) => { scheduler.Stop(); ConsiderScan(); };
        release.Tick += (_, _) => { release.Stop(); CloseMarker(); };
        expiry.Tick += (_, _) => ExpireMissing();
        ApplyFollowPreference();
    }

    internal FrameworkElement SettingsPanel() => new BearingSettingsPanel(this, settings, preferences);
    internal IReadOnlyList<(string Id, string Name)> LayoutOptions => preferences.Presets.Select(preset => (preset.Id, preset.Name)).ToArray();
    internal string ActiveLayoutId => preferences.Active.Id;
    internal BearingRoi? BuiltInGuideRoi => BearingPreferences.BuiltInRoi(authorLayout);
    internal string GuideLayoutLabel => preferences.Active.Name + (TryingLayout ? "（试用）" : preferences.Active.BuiltIn ? "（内置）" : "");
    internal bool TryingLayout { get; private set; }
    internal string? GuideId { get; private set; }
    internal event Action? LayoutChanged;

    internal void SetFollowPreference(bool enabled)
    {
        if (!FollowAvailable || settings.EnableFollow == enabled) return;
        settings.EnableFollow = enabled;
        ApplyFollowPreference();
        save();
    }

    private void ApplyFollowPreference() => EnableFollow(FollowAvailable && settings.EnableFollow);

    internal void SetLanMode(bool host, bool client)
    {
        if (disposed || (!restoringLan && (host, client) == (LanHost, LanClient))) return;
        if (host && client) throw new ArgumentException("局域网角色不能同时为播放端和游戏端。");
        restoringLan = false;
        (LanHost, LanClient) = (host, client);
        remote = default;
        markerFailed = false;
        ApplyFollowPreference();
        if (host) placementEditor?.Close();
        // Entering the client role detaches the local video, including any in-flight scan.
        // A local -> host switch keeps even a paused video's filtered readings.
        Update(player, sample);
        LayoutChanged?.Invoke();
    }

    internal void SetRemoteDirections(double? arrowDegrees, double? viewDegrees)
    {
        if (disposed || !LanClient) return;
        static BearingReading? Reading(double? angle) =>
            angle is >= 0 and < 360 ? new BearingReading(angle.Value, 1) : null;
        remote = (Reading(arrowDegrees), Reading(viewDegrees));
        ShowMarker();
    }

    private (BearingReading? Arrow, BearingReading? View) ActiveReadings()
    {
        if (disposed) return default;
        if (!LanClient && (!eligible || player is not { Visible: true } source || source.Video != video || sample is null))
            return default;
        var (facing, cone) = LanClient ? remote : (arrow, view);
        return (arrowEnabled ? facing : null, viewEnabled ? cone : null);
    }

    internal (double? Arrow, double? View) ReadDirections()
    {
        var readings = ActiveReadings();
        return (readings.Arrow?.Degrees, readings.View?.Degrees);
    }

    internal void Update(BrowserPlayer? player, VideoSample? sample)
    {
        if (disposed) return;
        if (LanClient) (player, sample) = (null, null);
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
        if (changedMedia) ResetFollow();
        if (changedArrow || changedView || changedMedia || changedPlayback)
        {
            InvalidateScan();
            if (changedArrow || changedMedia) { arrowTracker.Reset(); arrow = null; arrowMissAt = 0; }
            if (changedView || changedMedia) { viewTracker.Reset(); view = null; viewMissAt = 0; }
            if (changedArrow || changedView) markerFailed = false;
        }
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

    private DisplayTarget? gameScreen;
    private bool hidden;
    private string? authorLayout;
    private long guideOwnerId;
    internal void SetGameScreen(DisplayTarget? next)
    {
        if (gameScreen == next) return;
        placementEditor?.Close();
        ResetFollow();
        gameScreen = next;
        preferences.SetScreen(next);
        ShowMarker();
        LayoutChanged?.Invoke();
    }

    internal void SetHidden(bool value)
    {
        if (hidden != value) ResetFollow();
        hidden = value;
        ShowMarker();
    }

    internal void OpenGuide(string id, long ownerId, string? owner)
    {
        if (disposed) return;
        // Part changes may repeat a BV with missing metadata. Keep a known UID
        // authoritative, but re-evaluate when the author first becomes known.
        if (GuideId == id && ownerId == 0)
        {
            if (guideOwnerId != 0 || string.IsNullOrWhiteSpace(owner)) return;
        }
        var layout = BearingPreferences.AuthorLayout(ownerId, owner);
        guideOwnerId = ownerId;
        if (GuideId == id && layout == authorLayout) return;
        GuideId = id;
        authorLayout = layout;
        TryingLayout = false;
        preferences.SelectGuide(id, layout);
        ResetLayout();
        LayoutChanged?.Invoke();
    }

    internal void UsePreset(string id)
    {
        if (disposed) return;
        bool changed = preferences.Select(id);
        if (!changed && (id != ActiveLayoutId || GuideId == null)) return;
        TryingLayout = false;
        if (GuideId != null)
        {
            preferences.Remember(GuideId);
            Persist("已为这条攻略记住布局。");
        }
        if (changed) ResetLayout();
        LayoutChanged?.Invoke();
    }

    internal bool TryAutoLayout(string name, BearingRoi roi)
    {
        if (disposed || !preferences.Create(name, roi)) return false;
        TryingLayout = true;
        PresetChanged($"已另存「{name}」并开始试用。确认对齐后，可为本攻略记住。", reset: true);
        return true;
    }

    internal void RemoveLayout()
    {
        if (disposed || !preferences.RemoveActive()) return;
        TryingLayout = false;
        if (GuideId != null) preferences.SelectGuide(GuideId, authorLayout);
        PresetChanged("已删除布局。", reset: true);
    }

    internal void PresetChanged(string message, bool reset, bool remember = false)
    {
        if (disposed) return;
        if (remember)
        {
            TryingLayout = false;
            if (GuideId != null) preferences.Remember(GuideId);
        }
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
        if (!settings.EnableBearing && !settings.EnableViewBearing) return (null, current.Width, current.Height, FrameArea.Entire);
        var requested = zoom is { } roi ? FrameArea.Around(roi, current.Width, current.Height, view) : FrameArea.Entire;
        if (requested is not { } area) return default;
        var context = source.Video;
        var pixels = await ReadAsync(source, area);
        if (disposed || !ReferenceEquals(source, player) || !source.Visible || source.Video != context ||
            sample is not { Seeking: false } latest || latest.Width != current.Width || latest.Height != current.Height ||
            !settings.EnableBearing && !settings.EnableViewBearing) return default;
        return (pixels, current.Width, current.Height, area);
    }

    internal void ResizeMarker(int radius, bool persist)
    {
        if (disposed || IsPlacingMarker) return;
        var placement = preferences.Placement with { Radius = radius };
        if (!placement.Valid) return;
        ResetFollow();
        preferences.CommitPlacement(placement);
        ShowMarker();
        if (persist) Persist("已保存标记大小。");
    }

    internal void PlaceMarker(Window launcher, Action finished, MarkerPlacement? suggested = null)
    {
        if (disposed || LanHost || IsPlacingMarker) return;
        var previousState = launcher.WindowState;
        var launcherClosed = false;
        var editor = new MarkerPlacementEditor(launcher, suggested ?? preferences.Placement, gameScreen?.Bounds);
        ResetFollow();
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
                preferences.CommitPlacement(editor.Placement);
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
        retryAfter = 0;
        readNotice = null;
        scheduler.Stop();
    }

    private void ResetLayout()
    {
        ResetFollow();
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
        if ((narrow ?? wide) is not { } first)
        {
            ReportReadNotice("小地图圆心太靠近视频边缘，无法取样。");
            return;
        }
        // A new batch is scheduled only after both the bridge and recognition finish. No queued frames.
        (scanning, nextScan) = (true, now + ScanInterval);
        _ = ScanAsync(source, media, generation, first, narrow, wide);
    }

    private async Task ScanAsync(BrowserPlayer source, VideoSample media, long stamp, FrameArea first, FrameArea? narrow, FrameArea? wide)
    {
        try
        {
            var separate = wide is { } coneArea && first != coneArea;
            var areas = separate ? new[] { first.Request, wide!.Value.Request } : new[] { first.Request };
            var result = await ReadBridgeAsync(source, "frameBatch", new { generation = stamp, media.Url, media.Width, media.Height, areas });
            // A repeated/paused/unready frame is not a failed recognition and must not drive either tracker.
            if (result == "null" || !Current(source, stamp)) return;
            var (readable, facing, cone) = await Task.Run(() => AnalyzeBatch(result, separate, narrow, wide));
            if (!Current(source, stamp)) return;
            retryAfter = readable ? 0 : Environment.TickCount64 + UnreadableRetryInterval;
            ReportReadNotice(readable ? null : "视频像素暂不可读，方位标记已暂停。");
            ApplyReadings(facing, cone);
        }
        finally
        {
            scanning = false;
            ConsiderScan();
        }
    }

    private (bool Readable, BearingReading? Arrow, ConeDetection Cone) AnalyzeBatch(string result, bool separate, FrameArea? narrow, FrameArea? wide)
    {
        if (BearingFrame.DecodePixels(result, separate ? 2 : 1) is not { } pixels) return default;
        var edge = BearingFrame.Edge;
        var arrowResult = narrow is { } small ? arrowRecognizer.Recognize(new RgbaSquare(pixels, edge), small.SourceEdge) : default;
        var coneResult = wide is { } large ? coneRecognizer.Recognize(
            new RgbaSquare(pixels, edge, edge * 4, separate ? BearingFrame.Bytes : 0), large.SourceEdge) : default;
        return (true, arrowResult.Reading, coneResult);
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
        (arrowEnabled || viewEnabled) && arrowEnabled == settings.EnableBearing && viewEnabled == settings.EnableViewBearing &&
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
        var (facing, cone) = ActiveReadings();
        if (LanHost || samplingGame || hidden || IsPlacingMarker || (facing is null && cone is null && offset is null))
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
            marker.Draw(preferences.Placement, facing, cone, animate: LanClient || player != null && sample != null && Playing(player, sample), guideOffset: offset);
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
        EnableFollow(false);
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
