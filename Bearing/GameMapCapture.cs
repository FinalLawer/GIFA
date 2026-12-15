using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Gifa.Bearing;

internal static class GameMapCapture
{
    internal static RgbaSquare? Read(MarkerPlacement placement)
    {
        if (placement.X is not int x || placement.Y is not int y || !placement.Valid) return null;
        const int n = BearingFrame.Edge;
        var half = (int)Math.Round(placement.Radius * MarkerDesktop.RingScale * FrameArea.MapSpan / 2);
        var bounds = new Rectangle(x - half, y - half, half * 2, half * 2);
        if (!System.Windows.Forms.Screen.AllScreens.Any(s => s.Bounds.Contains(bounds))) return null;
        try
        {
            using var capture = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
            using (var graphics = Graphics.FromImage(capture))
                graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            using var scaled = new Bitmap(n, n, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(scaled))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                graphics.DrawImage(capture, 0, 0, n, n);
            }
            var rgba = new byte[BearingFrame.Bytes];
            var bits = scaled.LockBits(new Rectangle(0, 0, n, n), ImageLockMode.ReadOnly, scaled.PixelFormat);
            try { Marshal.Copy(bits.Scan0, rgba, 0, rgba.Length); }
            finally { scaled.UnlockBits(bits); }
            for (int i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
            return new(rgba, n);
        }
        catch (Exception error) when (error is Win32Exception or ExternalException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
