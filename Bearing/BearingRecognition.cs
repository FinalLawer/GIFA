namespace Gifa.Bearing;

internal static class BearingAngles
{
    internal static double Wrap(double angle) => (angle % 360 + 360) % 360;
    internal static double Difference(double angle, double from) => Wrap(angle - from + 180) - 180;
    internal static double AngleOf(double dx, double dy) => Wrap(Math.Atan2(dy, dx) * 180 / Math.PI);
    internal static double Compass(double angle) => Wrap(90 - angle);
}

internal readonly record struct BearingReading(double Degrees, double Confidence);
internal readonly record struct ArrowDetection(BearingReading? Reading, int CyanCount, int Area,
    double CenterX, double CenterY, double TipFraction);
internal readonly record struct ConeDetection(BearingReading? Reading, double CyanFraction, double Rise, double Fall);

internal readonly record struct RgbaSquare(byte[] Pixels, int Edge, int Stride, int Offset)
{
    internal RgbaSquare(byte[] pixels, int edge) : this(pixels, edge, edge * 4, 0) { }
    internal int At(int px, int py) => Offset + py * Stride + px * 4;
    internal RgbaSquare Crop(int edge, int shiftX = 0, int shiftY = 0)
    {
        var margin = (Edge - edge + 1) / 2;
        return new(Pixels, edge, Stride, At(margin + shiftX, margin + shiftY));
    }
    internal int Cyan(int px, int py)
    {
        var offset = At(px, py);
        return Math.Min(Pixels[offset + 1], Pixels[offset + 2]) - Pixels[offset];
    }
}

internal sealed class ArrowRecognizer
{
    private const int Bins = 72;
    private static readonly (int X, int Y)[] Shifts =
        [(-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (1, 1), (-1, 1), (1, -1)];
    private readonly int[] histogram = new int[511];
    private int[] labels = [];
    private int[] stack = [];

    internal ArrowDetection Recognize(RgbaSquare frame, double sourceEdge)
    {
        var original = Analyze(frame, sourceEdge);
        var edge = frame.Edge;
        if (original.Reading is not null || edge < 40 || original.CyanCount < edge * edge * .025) return original;

        var shift = Math.Max(1, (int)Math.Floor(edge * .025 + .5));
        var insetEdge = edge - 2 * shift;
        List<ArrowDetection> candidates = new(Shifts.Length);
        foreach (var (dx, dy) in Shifts)
        {
            var result = Analyze(frame.Crop(insetEdge, dx * shift, dy * shift), sourceEdge * insetEdge / edge);
            if (result.Reading is not { Confidence: >= .5 } || result.TipFraction > .28 ||
                result.CenterX * result.CenterX + result.CenterY * result.CenterY > insetEdge * insetEdge * .01 ||
                result.Area > insetEdge * insetEdge * .1) continue;
            candidates.Add(result with { CenterX = result.CenterX + dx * shift, CenterY = result.CenterY + dy * shift });
        }
        ArrowDetection[] cluster = [];
        foreach (var candidate in candidates)
        {
            var group = candidates.Where(other => Math.Abs(BearingAngles.Difference(
                other.Reading!.Value.Degrees, candidate.Reading!.Value.Degrees)) <= 12).ToArray();
            if (group.Length > cluster.Length) cluster = group;
        }
        if (cluster.Length < 3 || cluster.Length * 2 <= candidates.Count) return original;
        var best = cluster.MaxBy(option => option.Reading!.Value.Confidence);
        var angle = best.Reading!.Value.Degrees;
        var correction = cluster.Average(option => BearingAngles.Difference(option.Reading!.Value.Degrees, angle));
        return best with { Reading = new(BearingAngles.Wrap(angle + correction), Math.Min(.68, best.Reading.Value.Confidence)) };
    }

    private ArrowDetection Analyze(RgbaSquare frame, double sourceEdge)
    {
        var edge = frame.Edge;
        var length = edge * edge;
        var middle = (edge - 1) / 2d;
        if (labels.Length < length) { labels = new int[length]; stack = new int[length]; }
        else Array.Clear(labels, 0, length);
        var percentile = CyanPercentile(frame);
        if (percentile < 100) return default;
        var threshold = Math.Max(112, percentile * .74);
        var minRadiusSquared = Math.Pow(edge * .04, 2);
        var maxRadiusSquared = Math.Pow(edge * .50, 2);
        var cyanCount = 0;
        for (var row = 0; row < edge; row++)
        for (var col = 0; col < edge; col++)
        {
            var dx = col - middle;
            var dy = row - middle;
            var rhoSquared = dx * dx + dy * dy;
            if (rhoSquared < minRadiusSquared || rhoSquared > maxRadiusSquared || frame.Cyan(col, row) < threshold) continue;
            labels[row * edge + col] = -1;
            cyanCount++;
        }
        var empty = new ArrowDetection(null, cyanCount, 0, 0, 0, 0);
        if (cyanCount < 12) return empty;

        var bestId = 0;
        var bestArea = 0;
        var centerX = 0d;
        var centerY = 0d;
        var id = 0;
        for (var seed = 0; seed < length; seed++)
        {
            if (labels[seed] != -1) continue;
            var top = 0;
            var area = 0;
            var sumX = 0;
            var sumY = 0;
            id++;
            Push(seed);
            while (top > 0)
            {
                var current = stack[--top];
                var row = current / edge;
                var col = current % edge;
                area++;
                sumX += col;
                sumY += row;
                if (col > 0) Push(current - 1);
                if (col + 1 < edge) Push(current + 1);
                if (row > 0) Push(current - edge);
                if (row + 1 < edge) Push(current + edge);
            }
            if (area > bestArea)
            {
                bestId = id;
                bestArea = area;
                centerX = (double)sumX / area - middle;
                centerY = (double)sumY / area - middle;
            }

            void Push(int index)
            {
                if (labels[index] != -1) return;
                labels[index] = id;
                stack[top++] = index;
            }
        }

        var minArea = Math.Clamp(120 * Math.Pow(edge / Math.Max(64, sourceEdge), 2), length * .002, length * .035);
        empty = empty with { Area = bestArea, CenterX = centerX, CenterY = centerY };
        if (bestArea < minArea || bestArea > length * .30 ||
            centerX * centerX + centerY * centerY > Math.Pow(edge * .25, 2)) return empty;

        Span<double> far = stackalloc double[Bins];
        Span<double> smooth = stackalloc double[Bins];
        far.Clear();
        for (var index = 0; index < length; index++)
        {
            if (labels[index] != bestId) continue;
            var dx = index % edge - middle;
            var dy = middle - index / edge;
            var bin = Math.Min(Bins - 1, (int)(BearingAngles.AngleOf(dx, dy) / 5));
            far[bin] = Math.Max(far[bin], Math.Sqrt(dx * dx + dy * dy));
        }
        var peak = 0d;
        for (var bin = 0; bin < Bins; bin++)
        {
            smooth[bin] = (far[(bin + Bins - 1) % Bins] + far[bin] * 2 + far[(bin + 1) % Bins]) / 4;
            peak = Math.Max(peak, smooth[bin]);
        }
        if (peak < edge * .10) return empty;

        Span<Peak> peaks = stackalloc Peak[6];
        var peakCount = 0;
        while (peakCount < peaks.Length)
        {
            var strongest = -1;
            for (var bin = 0; bin < Bins; bin++)
            {
                if (smooth[bin] < peak * .5 || smooth[bin] < smooth[(bin + Bins - 1) % Bins] ||
                    smooth[bin] < smooth[(bin + 1) % Bins] || strongest >= 0 && smooth[bin] <= smooth[strongest]) continue;
                var overlaps = false;
                for (var previous = 0; previous < peakCount; previous++)
                    overlaps |= Math.Abs(BearingAngles.Difference(peaks[previous].Angle, (bin + .5) * 5)) < 25;
                if (!overlaps) strongest = bin;
            }
            if (strongest < 0) break;
            peaks[peakCount++] = new Peak((strongest + .5) * 5, smooth[strongest], SpanOf(far, strongest));
        }
        if (peakCount < 3) return empty;

        for (var index = 0; index < length; index++)
        {
            if (labels[index] != bestId) continue;
            var dx = index % edge - middle;
            var dy = middle - index / edge;
            var rho = Math.Sqrt(dx * dx + dy * dy);
            var angle = BearingAngles.AngleOf(dx, dy);
            for (var candidate = 0; candidate < peakCount; candidate++)
            {
                ref var corner = ref peaks[candidate];
                if (rho < corner.Distance * .92 || Math.Abs(BearingAngles.Difference(angle, corner.Angle)) > 16) continue;
                corner.X += dx / rho;
                corner.Y += dy / rho;
                corner.Farthest = Math.Max(corner.Farthest, rho);
            }
        }

        Span<Corner> corners = stackalloc Corner[6];
        var count = 0;
        foreach (var candidate in peaks[..peakCount])
        {
            if (candidate.Farthest > 0)
                corners[count++] = new(BearingAngles.AngleOf(candidate.X, candidate.Y), candidate.Farthest, candidate.Span);
        }
        Triple? chosen = null;
        for (var nose = 0; nose < count; nose++)
        for (var tail1 = 0; tail1 < count; tail1++)
        for (var tail2 = tail1 + 1; tail2 < count; tail2++)
        {
            if (nose == tail1 || nose == tail2) continue;
            var triple = Evaluate(corners[nose], corners[tail1], corners[tail2]);
            if (triple is { } candidate && (chosen is null || candidate.Score > chosen.Value.Score)) chosen = candidate;
        }
        if (chosen is not { AngularMargin: > 4, RadialMargin: > -.12, Flatness: >= -.4, Score: > .25 } best) return empty;

        var confidence = Math.Clamp(best.AngularMargin / 22, 0, 1) * .3 +
            Math.Clamp((best.RadialMargin + .08) / .30, 0, 1) * .24 +
            Math.Clamp(bestArea / (length * .05), 0, 1) * .18 + best.TailSymmetry * .16 +
            Math.Clamp((best.Flatness + .2) / 1.2, 0, 1) * .12;
        return empty with { Reading = new(best.Angle, confidence), TipFraction = peak / edge };
    }

    private int CyanPercentile(RgbaSquare frame)
    {
        Array.Clear(histogram);
        const int step = 4;
        var count = 0;
        for (var row = 0; row < frame.Edge; row += step)
        for (var col = 0; col < frame.Edge; col += step)
        {
            histogram[frame.Cyan(col, row) + 255]++;
            count++;
        }
        var rank = count - 1 - (int)Math.Floor(count * .99);
        for (var bin = 510; bin > 0; bin--)
        {
            if (rank < histogram[bin]) return bin - 255;
            rank -= histogram[bin];
        }
        return -255;
    }

    private static int SpanOf(ReadOnlySpan<double> far, int bin)
    {
        var span = 1;
        var threshold = far[bin] * .86;
        for (var offset = 1; offset < 13; offset++)
        {
            var left = far[(bin + Bins - offset) % Bins] >= threshold;
            var right = far[(bin + offset) % Bins] >= threshold;
            if (!left && !right) break;
            if (left) span++;
            if (right) span++;
        }
        return span;
    }

    private static Triple? Evaluate(Corner nose, Corner tail1, Corner tail2)
    {
        var tailOffset = BearingAngles.Difference(tail2.Angle, tail1.Angle);
        var separation = Math.Abs(tailOffset);
        var left = Math.Abs(BearingAngles.Difference(nose.Angle, tail1.Angle));
        var right = Math.Abs(BearingAngles.Difference(nose.Angle, tail2.Angle));
        var angle = BearingAngles.Wrap(tail1.Angle + tailOffset / 2 + 180);
        var error = Math.Abs(BearingAngles.Difference(nose.Angle, angle));
        var tailMin = Math.Min(tail1.Distance, tail2.Distance);
        var flatness = Math.Clamp((nose.Span - (tail1.Span + tail2.Span) / 2d) / 4, -1, 1);
        if (separation is <= 60 or >= 150 || left is < 95 or > 162 || right is < 95 or > 162 ||
            error > 15 || nose.Distance >= tailMin * 1.02 || flatness <= -.5) return null;
        var angularMargin = Math.Min(left, right) - separation;
        var radialMargin = (tailMin - nose.Distance) / Math.Max(1, nose.Distance);
        var symmetry = 1 - Math.Abs(tail1.Distance - tail2.Distance) / Math.Max(1, Math.Max(tail1.Distance, tail2.Distance));
        var score = Math.Min(angularMargin, 25) / 45 + radialMargin * 1.5 + symmetry * .25 +
            (1 - error / 15) * .5 + flatness * .45;
        return new(angle, angularMargin, radialMargin, symmetry, flatness, score);
    }

    private record struct Peak(double Angle, double Distance, int Span)
    {
        internal double X, Y, Farthest;
    }
    private readonly record struct Corner(double Angle, double Distance, int Span);
    private readonly record struct Triple(double Angle, double AngularMargin, double RadialMargin,
        double TailSymmetry, double Flatness, double Score);
}
