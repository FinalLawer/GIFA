using System.IO;
using System.Text.Json;
using System.Windows;
using Gifa.Core;

namespace Gifa.Routes;

internal readonly record struct RoutePoint(double Time, double EndTime, Point Position);

internal sealed class RouteSegment(string map, RoutePoint[] points)
{
    internal string Map { get; } = map;
    internal RoutePoint[] Points { get; } = points;
    internal double Start => Points[0].Time;
    internal double End => Points[^1].EndTime;

    internal Point PositionAt(double time)
    {
        time = Math.Clamp(time, Start, End);
        var lo = 0;
        var hi = Points.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (Points[mid].Time <= time) lo = mid + 1;
            else hi = mid;
        }
        var index = Math.Max(0, lo - 1);
        var point = Points[index];
        if (time <= point.EndTime || index + 1 == Points.Length) return point.Position;
        var next = Points[index + 1];
        return point.Position + (next.Position - point.Position) * ((time - point.EndTime) / (next.Time - point.EndTime));
    }
}

internal sealed class GuideRoute
{
    private const int MaxFileSize = 8 * 1024 * 1024;
    private const int MaxPoints = 60_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 16 };
    private readonly RouteSegment[] segments;
    private readonly RouteSegment[] spots;

    private GuideRoute(BiliVideo video, long cid, double duration, RouteSegment[] segments, RouteSegment[] spots)
    {
        (Video, Cid, Duration, this.segments, this.spots) = (video, cid, duration, segments, spots);
    }

    internal BiliVideo Video { get; }
    internal long Cid { get; }
    internal double Duration { get; }

    internal RouteSegment? At(double time) => At(segments, time) ?? At(spots, time);

    private static RouteSegment? At(RouteSegment[] items, double time)
    {
        // Prefer the segment that actually contains the playhead at a cut.
        var lo = 0;
        var hi = items.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (items[mid].Start <= time) lo = mid + 1;
            else hi = mid;
        }
        if (lo > 0 && time <= items[lo - 1].End + .5) return items[lo - 1];
        return lo < items.Length && items[lo].Start - time <= .5 ? items[lo] : null;
    }

    internal static string? PathFor(string folder, BiliVideo video) =>
        video.Part > 0 && BiliAddress.NormalizeId(video.Id) is { } id && id.StartsWith("BV", StringComparison.Ordinal)
            ? Path.Combine(folder, $"{id}_p{video.Part}.json") : null;

    internal static GuideRoute Read(string file) => Parse(ReadBytes(file));

    internal static GuideRoute Import(string file, string folder)
    {
        var bytes = ReadBytes(file);
        var route = Parse(bytes);
        var destination = PathFor(folder, route.Video)!;
        Directory.CreateDirectory(folder);
        var pending = Path.Combine(folder, $".import-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(pending, bytes);
            File.Move(pending, destination, overwrite: true);
        }
        finally { File.Delete(pending); }
        return route;
    }

    private static byte[] ReadBytes(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length is <= 0 or > MaxFileSize) throw new InvalidDataException("路线文件应小于 8 MiB。");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static GuideRoute Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        var file = JsonSerializer.Deserialize<RouteFile>(bytes, Json);
        if (file is not { FormatVersion: 1, Video: { Site: "bilibili", Page: > 0, Cid: > 0 } video, Route: { } route } ||
            BiliAddress.NormalizeId(video.Bvid) is not { } id || !id.StartsWith("BV", StringComparison.Ordinal) ||
            !double.IsFinite(video.Duration) || video.Duration <= 0)
            throw new InvalidDataException("需要含 BV 号、分 P 和 CID 的 BetterGI 视频路线（格式 1）。");

        var segments = new List<RouteSegment>();
        var spots = new List<RouteSegment>();
        var count = 0;
        foreach (var segment in route.Segments ?? [])
        {
            if (segment?.Points is not { Length: > 0 } || !ValidMap(segment.Map)) throw InvalidPoint();
            var points = new List<RoutePoint>();
            var end = -1d;
            foreach (var point in segment.Points)
            {
                var next = PointFrom(point);
                if (next.Time < end || points.Count > 0 && next.Time <= points[^1].Time) throw InvalidPoint();
                end = next.EndTime;
                // A BetterGI gap belongs to the incoming edge. Keep the end point and break the line.
                if (point!.Gap && points.Count > 0) Flush();
                points.Add(next);
            }
            Flush();

            void Flush()
            {
                segments.Add(new(segment.Map!, points.ToArray()));
                points.Clear();
            }
        }
        foreach (var spot in route.Spots ?? [])
        {
            if (spot is null || !ValidMap(spot.Map)) throw InvalidPoint();
            spots.Add(new(spot.Map!, [PointFrom(spot)]));
        }
        var ordered = segments.OrderBy(part => part.Start).ToArray();
        for (var i = 1; i < ordered.Length; i++)
            if (ordered[i].Start < ordered[i - 1].End) throw InvalidPoint();
        if (count == 0) throw new InvalidDataException("路线文件里没有已定位的点。");
        return new(new(id, video.Page), video.Cid, video.Duration, ordered, spots.OrderBy(part => part.Start).ToArray());

        RoutePoint PointFrom(FilePoint? point)
        {
            if (++count > MaxPoints || point is not { Time: >= 0 and var time, X: { } x, Y: { } y } ||
                !double.IsFinite(time) || !double.IsFinite(x) || !double.IsFinite(y) ||
                Math.Abs(x) > 1_000_000 || Math.Abs(y) > 1_000_000)
                throw InvalidPoint();
            var end = point.EndTime ?? time;
            if (!double.IsFinite(end) || end < time || end > video.Duration + 1) throw InvalidPoint();
            return new(time, end, new(x, y));
        }
    }

    private static bool ValidMap(string? name) => name is { Length: > 0 and <= 32 } && name.All(char.IsAsciiLetter);
    private static InvalidDataException InvalidPoint() => new("路线坐标或时间无效。");

    private sealed record RouteFile(int FormatVersion, FileVideo? Video, FileRoute? Route);
    private sealed record FileVideo(string? Site, string? Bvid, int Page, long Cid, double Duration);
    private sealed record FileRoute(FileSegment?[]? Segments, FilePoint?[]? Spots);
    private sealed record FileSegment(string? Map, FilePoint?[]? Points);
    private sealed record FilePoint(double? Time, double? EndTime, double? X, double? Y, bool Gap, string? Map);
}
