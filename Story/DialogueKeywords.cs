using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Gifa.Story;

internal sealed class DialogueKeywords
{
    private const int Padding = 8;
    private const int RowStride = 72;
    private static readonly TimeSpan RecognitionInterval = TimeSpan.FromMilliseconds(250);
    private readonly Lazy<OcrEngine?> engine = new(CreateEngine);
    private byte[] pixels = [];
    private byte[] previousPixels = [];
    private StoryStep[] previousKeywords = [];
    private int previousWidth, previousInk;
    private long lastRecognition;
    private bool unavailable;

    // A null result lets the next sample try again when the option text is changing.
    internal async Task<StoryStep[]?> Read(Bitmap image, IReadOnlyList<Rectangle> rows)
    {
        if (unavailable || engine.Value is not { } recognizer)
            return [];

        var width = (rows.Max(row => row.Width) + 2 * Padding + 3) & ~3;
        var height = RowStride * rows.Count;
        if (pixels.Length != width * height)
            pixels = new byte[width * height];

        var ink = CopyText(image, rows, width);
        if (width == previousWidth && SameText())
            return previousKeywords;
        if (ink < 24)
        {
            (pixels, previousPixels) = (previousPixels, pixels);
            lastRecognition = Stopwatch.GetTimestamp();
            previousWidth = width;
            previousInk = 0;
            previousKeywords = [];
            return [];
        }
        if (lastRecognition != 0 && Stopwatch.GetElapsedTime(lastRecognition) < RecognitionInterval)
            return null;

        lastRecognition = Stopwatch.GetTimestamp();
        try
        {
            using var writer = new DataWriter();
            writer.WriteBytes(pixels);
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Gray8, width, height);
            var result = await recognizer.RecognizeAsync(bitmap);
            previousKeywords = MatchKeywords(result, rows.Count);
            (pixels, previousPixels) = (previousPixels, pixels);
            previousWidth = width;
            previousInk = ink;
            return previousKeywords;
        }
        catch (Exception error) when (error is ExternalException or NotSupportedException)
        {
            unavailable = true;
            return [];
        }
    }

    private int CopyText(Bitmap image, IReadOnlyList<Rectangle> rows, int width)
    {
        // Mask the bright glyphs and leave padding between choices so OCR keeps their lines apart.
        pixels.AsSpan().Fill(255);
        var data = image.LockBits(new(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var rowBytes = ArrayPool<byte>.Shared.Rent((width - 2 * Padding) * 4);
        var ink = 0;
        try
        {
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                for (var y = 0; y < row.Height; y++)
                {
                    Marshal.Copy(data.Scan0 + (row.Top + y) * data.Stride + row.Left * 4, rowBytes, 0, row.Width * 4);
                    var start = (index * RowStride + Padding + y) * width + Padding;
                    for (var x = 0; x < row.Width; x++)
                    {
                        var offset = x * 4;
                        var blue = rowBytes[offset];
                        var green = rowBytes[offset + 1];
                        var red = rowBytes[offset + 2];
                        var minimum = Math.Min(red, Math.Min(green, blue));
                        var maximum = Math.Max(red, Math.Max(green, blue));
                        byte value = 255;
                        if (maximum - minimum <= 42 && minimum >= 140)
                            value = (byte)Math.Clamp((225 - minimum) * 3, 0, 255);
                        else if (IsOrangeText(red, green, blue))
                            value = (byte)Math.Clamp((228 - red) * 4, 0, 255);

                        pixels[start + x] = value;
                        if (value < 160) ink++;
                    }
                }
            }
            return ink;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowBytes);
            image.UnlockBits(data);
        }
    }

    private bool SameText()
    {
        if (pixels.Length != previousPixels.Length)
            return false;
        if (pixels.AsSpan().SequenceEqual(previousPixels))
            return true;

        // Ignore a few antialiased pixels that change as the scenery behind the options moves.
        var tolerance = Math.Max(4, previousInk / 30);
        for (var i = 0; i < pixels.Length; i++)
            if (Math.Abs(pixels[i] - previousPixels[i]) > 32 && --tolerance == 0)
                return false;
        return true;
    }

    private static StoryStep[] MatchKeywords(OcrResult result, int count)
    {
        var lines = new StringBuilder?[count];
        foreach (var word in result.Lines.SelectMany(line => line.Words))
        {
            var row = (int)(word.BoundingRect.Y + word.BoundingRect.Height / 2) / RowStride;
            if ((uint)row >= (uint)count) continue;
            var text = lines[row] ??= new StringBuilder();
            foreach (var character in word.Text)
                if (!char.IsWhiteSpace(character))
                    text.Append(character);
        }

        return lines.Select(line => Classify(line?.ToString() ?? "")).ToArray();
    }

    private static StoryStep Classify(string text)
    {
        if (text.Contains("每日", StringComparison.Ordinal) || text.Contains("委托", StringComparison.Ordinal) ||
            text.Contains("委託", StringComparison.Ordinal))
            return StoryStep.DailyReward;
        return text.Contains("派遣", StringComparison.Ordinal)
            ? StoryStep.ExpeditionCollect
            : StoryStep.Dialogue;
    }

    private static OcrEngine? CreateEngine()
    {
        try
        {
            return OcrEngine.TryCreateFromLanguage(new Language("zh-CN")) ??
                OcrEngine.TryCreateFromLanguage(new Language("zh-TW"));
        }
        catch (Exception error) when (error is ExternalException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool IsOrangeText(int red, int green, int blue) =>
        red >= 180 && green is >= 90 and <= 230 && blue <= 145 &&
        red - blue >= 70 && green - blue >= 25;
}
