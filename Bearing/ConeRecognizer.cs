namespace Gifa.Bearing;

internal sealed class ConeRecognizer
{
    internal const double MapCyanFraction = .0015;
    private const int AngularBins = 120;
    private const int RadialBins = 12;
    private const int HalfWidth = 15;
    private readonly Dictionary<int, short[]> polarMaps = [];
    private byte[] white = [];
    private bool[] excluded = [];
    private int[] queue = [];

    internal ConeDetection Recognize(RgbaSquare frame, double sourceEdge)
    {
        var outer = Analyze(frame);
        if (sourceEdge < 380 || outer.CyanFraction < MapCyanFraction ||
            (outer.Reading is not null && Math.Min(outer.Rise, outer.Fall) >= .095)) return outer;
        var inner = Analyze(frame.Crop((int)Math.Floor(frame.Edge * .64 + .5)));
        if (inner.Reading is not { } view || Math.Min(inner.Rise, inner.Fall) < .14 ||
            (outer.Reading is { } original && Math.Abs(BearingAngles.Difference(view.Degrees, original.Degrees)) < 18))
            return outer;
        return inner with { CyanFraction = outer.CyanFraction, Reading = view with { Confidence = Math.Min(view.Confidence, .75) } };
    }

    private ConeDetection Analyze(RgbaSquare frame)
    {
        var edge = frame.Edge;
        var length = edge * edge;
        if (white.Length < length) { white = new byte[length]; excluded = new bool[length]; queue = new int[length]; }
        else Array.Clear(excluded, 0, length);
        var cyanCount = 0;
        var paleCount = 0;
        for (var index = 0; index < length; index++)
        {
            var offset = frame.At(index % edge, index / edge);
            var red = frame.Pixels[offset];
            var green = frame.Pixels[offset + 1];
            var blue = frame.Pixels[offset + 2];
            var lightest = Math.Max(red, Math.Max(green, blue));
            var darkest = Math.Min(red, Math.Min(green, blue));
            if (Math.Min(green, blue) - red >= 80) cyanCount++;
            if (darkest >= 232) paleCount++;
            white[index] = darkest >= 252 ? (byte)2 : darkest >= 236 && lightest >= 244 ? (byte)1 : (byte)0;
        }
        var cyanFraction = (double)cyanCount / length;
        var minWhite = paleCount > length / 2 ? 2 : 1;
        var maxWhiteArea = Math.Max(12, (int)Math.Floor(length * .06));
        var dilation = Math.Max(1, (int)Math.Floor(edge / 90d + .5));
        for (var seed = 0; seed < length; seed++)
        {
            if (white[seed] < minWhite) continue;
            white[seed] = 0;
            queue[0] = seed;
            var count = 1;
            for (var head = 0; head < count; head++)
            {
                var current = queue[head];
                var row = current / edge;
                var col = current % edge;
                for (var yy = Math.Max(0, row - 1); yy <= Math.Min(edge - 1, row + 1); yy++)
                for (var xx = Math.Max(0, col - 1); xx <= Math.Min(edge - 1, col + 1); xx++)
                {
                    var neighbor = yy * edge + xx;
                    if (white[neighbor] < minWhite) continue;
                    white[neighbor] = 0;
                    queue[count++] = neighbor;
                }
            }
            if (count > maxWhiteArea) continue;
            for (var index = 0; index < count; index++)
            {
                var row = queue[index] / edge;
                var col = queue[index] % edge;
                for (var yy = Math.Max(0, row - dilation); yy <= Math.Min(edge - 1, row + dilation); yy++)
                for (var xx = Math.Max(0, col - dilation); xx <= Math.Min(edge - 1, col + dilation); xx++)
                    excluded[yy * edge + xx] = true;
            }
        }

        var cellOf = PolarMap(edge);
        Span<Cell> cells = stackalloc Cell[AngularBins * RadialBins];
        cells.Clear();
        for (var index = 0; index < length; index++)
        {
            var polar = cellOf[index];
            if (polar < 0) continue;
            ref var cell = ref cells[polar];
            cell.Total++;
            if (excluded[index]) continue;
            var offset = frame.At(index % edge, index / edge);
            cell.Red += frame.Pixels[offset];
            cell.Green += frame.Pixels[offset + 1];
            cell.Blue += frame.Pixels[offset + 2];
            cell.Visible++;
        }

        Span<double> profile = stackalloc double[AngularBins];
        profile.Clear();
        Span<double> layers = stackalloc double[RadialBins];
        for (var angle = 0; angle < AngularBins; angle++)
        {
            var count = 0;
            for (var radius = 0; radius < RadialBins; radius++)
            {
                var ring = radius * AngularBins;
                var left = Side(cells[ring + Bin(angle - 1)], cells[ring + Bin(angle - 2)]);
                var right = Side(cells[ring + Bin(angle + 1)], cells[ring + Bin(angle + 2)]);
                if (left is not { } leftColor || right is not { } rightColor) continue;
                var sign = rightColor.Luminance >= leftColor.Luminance ? 1 : -1;
                var delta = sign > 0 ? rightColor - leftColor : leftColor - rightColor;
                var headroom = new Color(255, 255, 255) - (sign > 0 ? leftColor : rightColor);
                var denominator = headroom.Dot(headroom);
                var nearWhite = headroom.Max < 18;
                if (denominator < 300 && (!nearWhite || denominator < 108)) continue;
                var alpha = delta.Dot(headroom) / denominator;
                if ((nearWhite && delta.MaxAbs < 1.5) || alpha > .45) continue;
                var allowed = headroom * (.3 * alpha);
                var residual = delta - headroom * alpha;
                layers[count++] = Math.Abs(residual.Red) <= 4 + allowed.Red &&
                    Math.Abs(residual.Green) <= 4 + allowed.Green && Math.Abs(residual.Blue) <= 4 + allowed.Blue ? sign * alpha : 0;
            }
            var need = Math.Max(5, count / 2 + 1);
            if (count < need) continue;
            layers[..count].Sort();
            var rising = layers[count - need];
            var falling = layers[need - 1];
            profile[angle] = rising > 0 ? rising : falling < 0 ? falling : 0;
        }

        var bestScore = 0d;
        var bestRise = 0d;
        var bestFall = 0d;
        var bestAxis = 0d;
        for (var halfBin = 0; halfBin < AngularBins * 2; halfBin++)
        {
            var whole = halfBin / 2;
            var rise = Evidence(profile, whole - HalfWidth, 1);
            var fall = Evidence(profile, whole + HalfWidth, -1);
            if (halfBin % 2 != 0)
            {
                rise = Math.Max(rise, Evidence(profile, whole + 1 - HalfWidth, 1));
                fall = Math.Max(fall, Evidence(profile, whole + 1 + HalfWidth, -1));
            }
            var score = rise + fall + .5 * Math.Min(rise, fall);
            if (score <= bestScore) continue;
            (bestScore, bestAxis, bestRise, bestFall) = (score, halfBin / 2d, rise, fall);
        }
        if (bestScore < .11) return new(null, cyanFraction, bestRise, bestFall);

        var risingEdge = bestRise > .02 ? Refine(profile, bestAxis - HalfWidth, 1) : null;
        var fallingEdge = bestFall > .02 ? Refine(profile, bestAxis + HalfWidth, -1) : null;
        if (risingEdge is { } leftEdge && fallingEdge is { } rightEdge)
            bestAxis = ((leftEdge + HalfWidth) * bestRise + (rightEdge - HalfWidth) * bestFall) / (bestRise + bestFall);
        else if (risingEdge is { } rise) bestAxis = rise + HalfWidth;
        else if (fallingEdge is { } fall) bestAxis = fall - HalfWidth;
        var confidence = Math.Clamp((bestScore - .06) / .34, 0, 1);
        return new(new(BearingAngles.Wrap((bestAxis + .5) * 3), confidence), cyanFraction, bestRise, bestFall);
    }

    private short[] PolarMap(int edge)
    {
        if (polarMaps.TryGetValue(edge, out var map)) return map;
        if (polarMaps.Count >= 4) polarMaps.Clear();
        map = new short[edge * edge];
        Array.Fill(map, (short)-1);
        var middle = (edge - 1) / 2d;
        var innerRadius = edge * .16;
        var outerRadius = edge * .48;
        for (var row = 0; row < edge; row++)
        for (var col = 0; col < edge; col++)
        {
            var dx = col - middle;
            var dy = middle - row;
            var rho = Math.Sqrt(dx * dx + dy * dy);
            if (rho < innerRadius || rho >= outerRadius) continue;
            var angle = Math.Min(AngularBins - 1, (int)(BearingAngles.AngleOf(dx, dy) / 3));
            var radius = Math.Min(RadialBins - 1, (int)((rho - innerRadius) * RadialBins / (outerRadius - innerRadius)));
            map[row * edge + col] = (short)(radius * AngularBins + angle);
        }
        return polarMaps[edge] = map;
    }

    private static int Bin(int angle) => (angle % AngularBins + AngularBins) % AngularBins;
    private static double Evidence(ReadOnlySpan<double> profile, int angle, int polarity) => Math.Max(0, polarity * profile[Bin(angle)]);
    private static double? Refine(ReadOnlySpan<double> profile, double center, int polarity)
    {
        var middle = (int)Math.Floor(center + .5);
        var weight = 0d;
        var sum = 0d;
        for (var bin = middle - 2; bin <= middle + 2; bin++)
        {
            var value = Evidence(profile, bin, polarity);
            weight += value;
            sum += value * bin;
        }
        return weight > 1e-6 ? sum / weight : null;
    }

    private static Color? Side(Cell first, Cell second)
    {
        var count = first.Visible + second.Visible;
        return count < 2 || count * 2 < first.Total + second.Total ? null :
            new Color((double)(first.Red + second.Red) / count, (double)(first.Green + second.Green) / count,
                (double)(first.Blue + second.Blue) / count);
    }

    private struct Cell { internal int Red, Green, Blue, Visible, Total; }
    private readonly record struct Color(double Red, double Green, double Blue)
    {
        internal double Luminance => Red + Green + Blue;
        internal double Max => Math.Max(Red, Math.Max(Green, Blue));
        internal double MaxAbs => Math.Max(Math.Abs(Red), Math.Max(Math.Abs(Green), Math.Abs(Blue)));
        internal double Dot(Color other) => Red * other.Red + Green * other.Green + Blue * other.Blue;
        public static Color operator -(Color first, Color second) => new(first.Red - second.Red, first.Green - second.Green, first.Blue - second.Blue);
        public static Color operator *(Color value, double scale) => new(value.Red * scale, value.Green * scale, value.Blue * scale);
    }
}
