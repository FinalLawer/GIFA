using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Gifa.Bearing;
using Gifa.Core;
using Gifa.Overlays;
using Gifa.Playback;
using Gifa.Story;

namespace Gifa.Routes;

internal sealed class GuidePositionLayer : IDisposable
{
    private readonly AppSettings settings;
    private readonly string folder;
    private readonly DispatcherTimer projection = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(280) };
    private BrowserPlayer? player;
    private VideoSample? media;
    private BiliVideo? video;
    private BearingRoi roi;
    private GuideRoute? guide;
    private RouteAtlas? atlas;
    private ProjectionWindow? window;
    private VideoMiniMap? pausedMap;
    private long positionVersion, loadVersion;
    private bool enabled, matching, failed, disposed;
    private string? fileIssue;

    private readonly record struct MiniMapFrame(double Time, byte[] Pixels);
    private sealed record VideoMiniMap(double Time, MapFeatures Features);
    private readonly record struct PositionReading(double Time, Point Position);

    internal GuidePositionLayer(string dataFolder, AppSettings settings)
    {
        this.settings = settings;
        folder = Path.Combine(dataFolder, "Routes");
        projection.Tick += (_, _) => _ = PaintAsync();
    }

    internal Func<string, Task<BiliMetadata?>>? Metadata { get; set; }
    internal event Action<string>? StatusChanged;
    internal string Status { get; private set; } = "博主位置标记已关闭。";

    internal void Update(BrowserPlayer? source, VideoSample? sample, BearingRoi layout, bool reset)
    {
        if (disposed) return;
        var nextVideo = source?.Video;
        var changed = enabled != settings.EnableFutureRoute || nextVideo != video || !ReferenceEquals(player, source);
        var changedLayout = layout != roi;
        (player, media, video, roi, enabled) = (source, sample, nextVideo, layout, settings.EnableFutureRoute);
        if (sample is { Playing: true }) pausedMap = null;
        if (!enabled)
        {
            if (changed)
            {
                ++loadVersion;
                guide = null;
                atlas = null;
                ResetPosition();
                Hide(close: true);
            }
            projection.Stop();
            SetStatus("博主位置标记已关闭。");
            return;
        }

        if (changed)
        {
            failed = false;
            Reload();
        }
        else if (reset || changedLayout) ResetPosition();

        if (HasVideo)
        {
            if (!failed) projection.Start();
        }
        else
        {
            projection.Stop();
            Hide(close: true);
            SetStatus(sample is { Seeking: true } or { MediaMatchesPart: false } ? "等待视频跳转完成。" : "打开视频浮窗后开始定位。");
        }
    }

    private void ResetPosition()
    {
        ++positionVersion;
        pausedMap = null;
        Hide();
    }

    internal async Task<string> ImportAsync(string path)
    {
        try
        {
            var imported = await Task.Run(() => GuideRoute.Import(path, folder));
            if (!disposed && enabled && video == imported.Video) Reload();
            return $"已导入 {imported.Video.Id} 第 {imported.Video.Part} P 的路线。";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return "无法导入路线。 " + (error is InvalidDataException ? error.Message : "请检查 JSON 文件和配置目录。");
        }
    }

    internal bool SelectAtlas(string path)
    {
        if (RouteAtlas.ResolveFolder(path) is not { } root) return false;
        settings.FutureRouteMapFolder = root;
        atlas = new RouteAtlas(root);
        ResetPosition();
        return true;
    }

    private bool HasVideo => player is { Visible: true } && media is
        { Ready: >= 2, Seeking: false, Ended: false, Width: > 0, Height: > 0, MediaMatchesPart: not false };

    private void Reload()
    {
        var version = ++loadVersion;
        guide = null;
        fileIssue = null;
        ResetPosition();
        if (video is { } part && GuideRoute.PathFor(folder, part) is { } path && File.Exists(path))
            _ = LoadAsync(part, path, version);
    }

    private async Task LoadAsync(BiliVideo part, string path, long version)
    {
        GuideRoute? loaded = null;
        string? issue = null;
        try
        {
            var candidate = await Task.Run(() => GuideRoute.Read(path));
            if (disposed || version != loadVersion) return;
            if (candidate.Video != part) issue = "路线文件的 BV 或分 P 不符。";
            else if (Metadata is not { } fetch || await fetch(part.Id) is not { } metadata ||
                metadata.Parts.FirstOrDefault(item => item.Number == part.Part)?.Cid != candidate.Cid)
                issue = "路线文件的 CID 无法确认或视频已更新。";
            else loaded = candidate;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
            System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            issue = "路线文件暂不可读。";
        }
        if (disposed || version != loadVersion) return;
        (guide, fileIssue) = (loaded, issue);
    }

    private RouteAtlas? GetAtlas()
    {
        if (atlas is not null) return atlas;
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var selected = settings.FutureRouteMapFolder;
        if (string.IsNullOrEmpty(selected) && desktop.Length != 0) selected = Path.Combine(desktop, "BetterGI");
        return !string.IsNullOrEmpty(selected) && RouteAtlas.ResolveFolder(selected) is { } folder
            ? atlas = new RouteAtlas(folder) : null;
    }

    private async Task PaintAsync()
    {
        if (disposed || !enabled || failed || !HasVideo || player is not { } source || media is not { } sample) return;
        if (StoryWindow.ForegroundGame() is not { } game ||
            ProjectionWindow.MonitorArea(game.Handle) is not { } monitor)
        {
            Hide();
            SetStatus("回到原神后显示博主位置。");
            return;
        }
        if (matching) return;

        var area = GuidePositionOverlay.MiniMapArea(game);
        var version = positionVersion;
        matching = true;
        try
        {
            var saved = !sample.Playing && pausedMap is { } cached && Math.Abs(cached.Time - sample.Position) < .08 ? cached : null;
            var frame = saved is null ? await ReadVideoFrameAsync(source, sample, roi) : null;
            if (!CanShow(version, game)) return;

            var segment = ImportedSegment(sample);
            var referenceMap = segment is not null ? GetAtlas() : null;
            var (gameReadable, videoMap, reading) = await Task.Run(() =>
            {
                if (StoryWindow.ForegroundGame() != game || GuidePositionOverlay.Capture(game, area) is not { } gameMap)
                    return (false, saved, (PositionReading?)null);

                var map = saved;
                if (map is null && frame is { } crop && MiniMapMatching.MiniMap(crop.Pixels) is { } features)
                    map = new VideoMiniMap(crop.Time, features);
                if (map is { } current && MiniMapMatching.Align(current.Features, gameMap, .62, 1.65) is { } match)
                    return (true, map, (PositionReading?)new PositionReading(current.Time, match.Transform.Apply(MiniMapMatching.Center)));

                if (segment is not null && referenceMap is not null)
                {
                    var position = segment.PositionAt(sample.Position);
                    if (referenceMap.Locate(segment.Map, position, gameMap) is { } transform)
                        return (true, map, (PositionReading?)new PositionReading(sample.Position, transform.Apply(position)));
                }
                return (true, map, (PositionReading?)null);
            });
            if (!CanShow(version, game) || media is not { } current) return;
            pausedMap = current.Playing ? null : videoMap;
            if (reading is not { } point)
            {
                Hide();
                SetStatus(!gameReadable ? "等待识别玩家小地图，请保持小地图可见。" :
                    videoMap is null ? "等待识别视频里的小地图，请核对上方标定。" :
                    "等待与玩家小地图对齐，请使用固定朝向并走到攻略所在区域。");
                return;
            }
            if (Math.Abs(current.Position - point.Time) > Math.Max(1, current.Rate))
            {
                Hide();
                return;
            }
            if (!GuidePositionOverlay.IsVisible(point.Position))
            {
                Hide();
                SetStatus("博主位置在玩家小地图范围外。");
                return;
            }

            var destination = new ProjectionArea(area.Left, area.Top, area.Width, area.Height, monitor.PixelsPerDip);
            window ??= new ProjectionWindow(destination, "GIFA 博主位置");
            window.SetArea(destination);
            GuidePositionOverlay.Draw(window.Visual, point.Position, destination.LogicalWidth);
            window.Show();
            SetStatus("已在小地图上标记博主位置。");
        }
        catch (Exception error) when (MatchingError(error) || error is Win32Exception or ExternalException or IOException or UnauthorizedAccessException or JsonException)
        {
            if (version == positionVersion) Fail(error);
        }
        finally { matching = false; }
    }

    private bool CanShow(long version, StoryTarget game)
    {
        if (disposed || version != positionVersion || !HasVideo) return false;
        if (StoryWindow.ForegroundGame() == game) return true;
        Hide();
        return false;
    }

    private RouteSegment? ImportedSegment(VideoSample sample)
    {
        if (guide is not { } file || sample.Duration <= 0) return null;
        if (Math.Abs(sample.Duration - file.Duration) <= 3) return file.At(sample.Position);
        guide = null;
        fileIssue = "路线文件的时长与当前视频不符。";
        return null;
    }

    private static async Task<MiniMapFrame?> ReadVideoFrameAsync(BrowserPlayer source, VideoSample sample, BearingRoi roi)
    {
        if (!roi.Valid) return null;
        var diameter = roi.Radius * 2;
        var height = diameter * sample.Width / sample.Height;
        var request = new
        {
            sample.Url, sample.Width, sample.Height, sample.MediaRevision,
            area = new { x = roi.CenterX - diameter / 2, y = roi.CenterY - height / 2, width = diameter, height }
        };
        try
        {
            const int length = MiniMapMatching.Edge * MiniMapMatching.Edge;
            const int encodedLength = (length + 2) / 3 * 4;
            var result = await source.CommandAsync("positionFrame", request);
            if (result == "null" || result.Length > encodedLength + 128) return null;
            using var document = JsonDocument.Parse(result);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("time", out var timestamp) ||
                timestamp.ValueKind != JsonValueKind.Number || !timestamp.TryGetDouble(out var time) || !double.IsFinite(time) ||
                time < 0 || !root.TryGetProperty("pixels", out var pixels) || pixels.ValueKind != JsonValueKind.String ||
                pixels.GetString() is not { Length: encodedLength } encoded) return null;
            var gray = new byte[length];
            return Convert.TryFromBase64String(encoded, gray, out var size) && size == length ? new MiniMapFrame(time, gray) : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or COMException or OperationCanceledException)
        {
            return null;
        }
    }

    private void SetStatus(string message)
    {
        if (enabled && fileIssue is { } issue) message = issue + " " + message;
        if (message == Status) return;
        Status = message;
        StatusChanged?.Invoke(message);
    }

    private void Hide(bool close = false)
    {
        if (close)
        {
            window?.Dispose();
            window = null;
        }
        else window?.Hide();
    }

    private static bool MatchingError(Exception error) => error is OpenCvSharp.OpenCVException or TypeInitializationException or
        DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    private void Fail(Exception error)
    {
        failed = true;
        projection.Stop();
        Hide(close: true);
        SetStatus("博主位置暂不可用。可关闭后重新开启。");
        StartupLog.Write("博主位置匹配失败", error);
    }

    public void Dispose()
    {
        disposed = true;
        ++positionVersion;
        ++loadVersion;
        projection.Stop();
        pausedMap = null;
        Hide(close: true);
        atlas = null;
    }
}
