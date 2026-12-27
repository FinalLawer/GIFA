using System.Runtime.InteropServices;
using OpenCvSharp;
using OpenCvSharp.Features2D;
using Point = System.Windows.Point;

namespace Gifa.Routes;

// Uniform scale, rotation and translation in pixel coordinates, with Y increasing downwards.
internal readonly record struct MapTransform(double A, double B, double X, double Y)
{
    internal double Scale => Math.Sqrt(A * A + B * B);

    internal Point Apply(Point point) => new(A * point.X - B * point.Y + X, B * point.X + A * point.Y + Y);

    internal MapTransform Then(MapTransform next)
    {
        var offset = next.Apply(new(X, Y));
        return new(next.A * A - next.B * B, next.B * A + next.A * B, offset.X, offset.Y);
    }

    internal MapTransform Inverse()
    {
        var norm = A * A + B * B;
        var inverse = new MapTransform(A / norm, -B / norm, 0, 0);
        var offset = inverse.Apply(new(-X, -Y));
        return inverse with { X = offset.X, Y = offset.Y };
    }
}

internal sealed record MapFeatures(Point2f[] Points, float[] Descriptors)
{
    internal Mat OpenDescriptors() => Mat.FromPixelData(Points.Length, 128, MatType.CV_32FC1, Descriptors);
}

internal readonly record struct MapMatch(MapTransform Transform, int Inliers);

internal static class MiniMapMatching
{
    internal const int Edge = 212;
    internal static Point Center => new(Edge / 2d, Edge / 2d);
    private const int MinMatches = 8;

    // The app runs matching on background workers. A single OpenCV thread per operation leaves room for the game.
    private static readonly Lazy<bool> Initialized = new(() =>
    {
        Cv2.SetNumThreads(1);
        return true;
    });

    internal static MapFeatures? MiniMap(byte[] gray)
    {
        _ = Initialized.Value;
        using var image = Mat.FromPixelData(Edge, Edge, MatType.CV_8UC1, gray);
        using var mask = new Mat(Edge, Edge, MatType.CV_8UC1, Scalar.Black);
        Cv2.Circle(mask, new OpenCvSharp.Point(Edge / 2, Edge / 2), 84, Scalar.White, -1);
        Cv2.Circle(mask, new OpenCvSharp.Point(Edge / 2, Edge / 2), 20, Scalar.Black, -1);
        return Extract(image, mask, 320);
    }

    internal static MapFeatures? Extract(Mat image, Mat? mask, int limit)
    {
        _ = Initialized.Value;
        using var sift = SIFT.Create(nFeatures: limit, contrastThreshold: .022);
        using var descriptors = new Mat();
        using var emptyMask = mask is null ? new Mat() : null;
        sift.DetectAndCompute(image, mask ?? emptyMask!, out var keys, descriptors);
        if (keys.Length < MinMatches) return null;
        var values = new float[checked(keys.Length * 128)];
        Marshal.Copy(descriptors.Data, values, 0, values.Length);
        return new(keys.Select(key => key.Pt).ToArray(), values);
    }

    internal static MapMatch? Align(MapFeatures from, MapFeatures to, double minScale, double maxScale)
    {
        using var left = from.OpenDescriptors();
        using var right = to.OpenDescriptors();
        using var matcher = new BFMatcher(NormTypes.L2);
        var pairs = matcher.KnnMatch(left, right, 2)
            .Where(pair => pair.Length == 2 && pair[0].Distance < .76f * pair[1].Distance)
            .Select(pair => pair[0])
            .OrderBy(match => match.Distance);
        var usedFrom = new HashSet<(int, int)>();
        var usedTo = new HashSet<(int, int)>();
        var source = new List<Point2f>();
        var target = new List<Point2f>();
        foreach (var match in pairs)
        {
            var a = from.Points[match.QueryIdx];
            var b = to.Points[match.TrainIdx];
            var fromCell = ((int)(a.X / 3), (int)(a.Y / 3));
            var toCell = ((int)(b.X / 3), (int)(b.Y / 3));
            if (usedFrom.Contains(fromCell) || !usedTo.Add(toCell)) continue;
            usedFrom.Add(fromCell);
            source.Add(a);
            target.Add(b);
        }
        if (source.Count < MinMatches) return null;

        using var sourceArray = InputArray.Create(source);
        using var targetArray = InputArray.Create(target);
        using var inlierMask = new Mat();
        using var fitted = Cv2.EstimateAffinePartial2D(sourceArray, targetArray, inlierMask,
            RobustEstimationAlgorithms.RANSAC, ransacReprojThreshold: 2.7, maxIters: 600);
        if (fitted is null || fitted.Empty()) return null;
        var result = new MapTransform(fitted.At<double>(0, 0), fitted.At<double>(1, 0), fitted.At<double>(0, 2), fitted.At<double>(1, 2));
        // Both minimaps use north-up orientation. Reject mirrored, rotated or implausibly scaled matches.
        if (result.Scale < minScale || result.Scale > maxScale || result.A <= 0 || Math.Abs(result.B) > result.A * .14)
            return null;
        var inliers = new List<Point2f>();
        for (var i = 0; i < source.Count; i++)
            if (inlierMask.At<byte>(i) != 0) inliers.Add(source[i]);
        if (inliers.Count < MinMatches || inliers.Count * 3 < source.Count ||
            inliers.Max(p => p.X) - inliers.Min(p => p.X) < 26 ||
            inliers.Max(p => p.Y) - inliers.Min(p => p.Y) < 26)
            return null;
        return new(result, inliers.Count);
    }
}
