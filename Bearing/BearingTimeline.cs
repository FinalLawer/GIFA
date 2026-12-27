namespace Gifa.Bearing;

internal readonly record struct BearingDetection(BearingReading? Arrow, ConeDetection Cone);

internal sealed class BearingTimeline
{
    private const int Capacity = 144;
    private const double MaxGap = .29;
    private readonly List<(double Time, BearingDetection Detection)> frames = new(Capacity);

    internal bool Dense { get; private set; }

    internal void Clear()
    {
        frames.Clear();
        Dense = false;
    }

    internal void Add(double position, double time, BearingDetection detection)
    {
        if (time <= position || (frames.Count > 0 && time <= frames[^1].Time)) return;
        Dense = false;
        if (frames.Count > 0 && time - frames[^1].Time <= MaxGap)
        {
            var previous = frames[^1].Detection;
            Dense = Turning(previous.Arrow, detection.Arrow) || Turning(previous.Cone.Reading, detection.Cone.Reading);
        }
        if (frames.Count == Capacity) frames.RemoveAt(0);
        frames.Add((time, detection));
    }

    internal void Trim(double position)
    {
        // Leave the preceding sample for interpolation at the next playback tick.
        var count = 0;
        while (count + 1 < frames.Count && frames[count + 1].Time <= position) count++;
        if (count > 0) frames.RemoveRange(0, count);
    }

    internal double[] Coverage()
    {
        if (frames.Count < 2) return [];
        var ranges = new List<double>();
        for (var i = 1; i < frames.Count; i++)
        {
            if (!Continuous(i)) continue;
            var start = frames[i - 1].Time;
            var end = frames[i].Time;
            if (ranges.Count > 0 && ranges[^1] == start) ranges[^1] = end;
            else { ranges.Add(start); ranges.Add(end); }
        }
        return ranges.ToArray();
    }

    internal bool TryRead(double time, out BearingDetection result)
    {
        for (var i = 1; i < frames.Count; i++)
        {
            var (rightTime, right) = frames[i];
            if (time >= rightTime) continue;
            var (leftTime, left) = frames[i - 1];
            if (time < leftTime || !Continuous(i)) break;
            var fraction = (time - leftTime) / (rightTime - leftTime);
            result = new(Interpolate(left.Arrow, right.Arrow, fraction),
                left.Cone with { Reading = Interpolate(left.Cone.Reading, right.Cone.Reading, fraction) });
            return true;
        }
        result = default;
        return false;
    }

    private bool Continuous(int rightIndex)
    {
        var left = frames[rightIndex - 1];
        var right = frames[rightIndex];
        return right.Time - left.Time <= MaxGap &&
            Continuous(left.Detection.Arrow, right.Detection.Arrow, .45) &&
            Continuous(left.Detection.Cone.Reading, right.Detection.Cone.Reading, .2) &&
            MapVisible(left.Detection) == MapVisible(right.Detection);
    }

    private static bool MapVisible(BearingDetection value) =>
        value.Arrow is not null || value.Cone.CyanFraction >= ConeRecognizer.MapCyanFraction;

    private static bool Continuous(BearingReading? left, BearingReading? right, double minimumConfidence) =>
        left is null && right is null ||
        left is { } a && right is { } b && Math.Min(a.Confidence, b.Confidence) >= minimumConfidence &&
        Math.Abs(BearingAngles.Difference(b.Degrees, a.Degrees)) <= 75;

    private static bool Turning(BearingReading? left, BearingReading? right) =>
        left is { } a && right is { } b
            ? Math.Abs(BearingAngles.Difference(b.Degrees, a.Degrees)) >= 24
            : left.HasValue != right.HasValue;

    private static BearingReading? Interpolate(BearingReading? left, BearingReading? right, double fraction)
    {
        if (left is not { } a || right is not { } b) return null;
        return new(BearingAngles.Wrap(a.Degrees + BearingAngles.Difference(b.Degrees, a.Degrees) * fraction),
            Math.Min(a.Confidence, b.Confidence));
    }
}
