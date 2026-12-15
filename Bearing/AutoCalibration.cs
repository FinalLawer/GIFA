using System.Text.Json;
using System.Runtime.InteropServices;
using Gifa.Input;
using Gifa.Core;

namespace Gifa.Bearing;

internal sealed partial class BearingLayer
{
    private bool samplingGame;
    internal sealed record MapPreview(BearingRoi Roi, FrameArea Area, RgbaSquare Frame, int Width, int Height, long Stamp, int Votes);
    internal bool StillCurrent(MapPreview result) => !disposed && eligible && generation == result.Stamp;
    internal async Task<MapPreview?> FindVideoMapAsync()
    {
        if (disposed || !eligible || player is not { Visible: true } source ||
            sample is not { Ready: >= 2, Seeking: false } start) return null;
        var stamp = generation;
        var profile = authorLayout;
        int w = start.Width, h = start.Height, side = Math.Min(w, (int)Math.Round(h * .62));
        if (side < 96) return null;
        var area = new FrameArea(0, 0, (double)side / w, (double)side / h, side);
        var found = new List<(MapCircle Map, RgbaSquare Frame)>();
        double previous = -1;
        for (int i = 0; i < (start.Playing ? 4 : 1); i++)
        {
            if (i > 0) await Task.Delay(150);
            if (disposed || generation != stamp || player != source || !source.Visible) return null;
            try
            {
                var json = await source.CommandAsync("mapSample", new { url = start.Url, width = w, height = h, side })
                    .WaitAsync(TimeSpan.FromSeconds(2));
                if (generation != stamp || json.Length > 520000) return null;
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("time", out var time) ||
                    !time.TryGetDouble(out var at) || !double.IsFinite(at) || at <= previous ||
                    !root.TryGetProperty("pixels", out var pixels) || pixels.ValueKind != JsonValueKind.String ||
                    !pixels.TryGetBytesFromBase64(out var bytes) || bytes.Length != 256 * 256 * 4) continue;
                previous = at;
                var frame = new RgbaSquare(bytes, 256);
                var match = await Task.Run(() => MapLocator.Locate(frame, profile));
                if (disposed || stamp != generation) return null;
                if (match is not { } circle) continue;
                found.Add((circle, frame));
            }
            catch (Exception e) when (e is JsonException or COMException or InvalidOperationException or TimeoutException or OperationCanceledException)
            { return null; }
        }
        var confirmed = MapLocator.Consensus(found.Select(f => f.Map).ToArray(), start.Playing);
        if (confirmed is not { } map) return null;
        var roi = map.Roi(side, w, h);
        if (!roi.Valid || FrameArea.Around(roi, w, h, false) == null) return null;
        return new(roi, area, found.First(f => f.Map == map).Frame, w, h, stamp, found.Count(f => MapLocator.Near(map, f.Map)));
    }

    internal static bool MatchesScreen(DisplayTarget? target, DisplayTarget[] screens, string mode) =>
        target == null ? mode != "dual" : screens.Any(s => s.Id == target.Id && s.Bounds == target.Bounds);
    internal event Action<string>? AlignmentFailed;
    internal void ReportAlignmentError(string message)
    {
        if (!disposed) AlignmentFailed?.Invoke(message);
    }

    internal async Task<MarkerPlacement> FindGameMapAsync(Action<int> countdown, bool compatibility, CancellationToken token)
    {
        if (LanHost) throw new InvalidOperationException("请在游戏端对齐小地图。");
        if (disposed || samplingGame || IsPlacingMarker) throw new InvalidOperationException("请先结束当前标定。");
        ResetFollow();
        samplingGame = true;
        try
        {
            ShowMarker();
            long deadline = Environment.TickCount64 + 10000;
            while (Environment.TickCount64 < deadline)
            {
                token.ThrowIfCancellationRequested();
                countdown((int)Math.Ceiling((deadline - Environment.TickCount64) / 1000d));
                await Task.Delay(200, token);
                if (disposed || LanHost) throw new OperationCanceledException();
                var handle = GameForeground.GetForegroundWindow();
                if (!GameForeground.IsActive(handle)) continue;
                await Task.Delay(400, token);
                if (disposed || LanHost) throw new OperationCanceledException();
                if (!GameForeground.IsActive(handle)) continue;
                if (Environment.TickCount64 >= deadline) break;
                var target = gameScreen;
                if (!MatchesScreen(target, DisplayTarget.Connected(), settings.ScreenMode))
                    throw new InvalidOperationException("指定的游戏屏不可用，请重新选择显示器或切换到单屏模式。");
                var snapshot = GameMapCapture.Snapshot(handle);
                var area = snapshot.Area(target?.Bounds);
                countdown(0);
                var frame = await GameMapCapture.CaptureAsync(snapshot, target?.Bounds, compatibility, token);
                var result = await Task.Run(() => MapLocator.Locate(frame), token);
                token.ThrowIfCancellationRequested();
                GameMapCapture.ConfirmCurrent(snapshot);
                if (disposed || LanHost || gameScreen != target || !MatchesScreen(target, DisplayTarget.Connected(), settings.ScreenMode) || !GameForeground.IsActive(handle))
                    throw new InvalidOperationException("前台或屏幕已变化，请重新标定。");
                if (result is { } map && map.Placement(area.Left, area.Top, area.Width) is { Valid: true } placement) return placement;
                throw new InvalidOperationException("已取得画面，未识别到小地图。请在探索画面露出圆形小地图和青色箭头后重试。");
            }
            throw new InvalidOperationException("未在 10 秒内切到原神，已取消取样。");
        }
        finally { samplingGame = false; ShowMarker(); }
    }
}
