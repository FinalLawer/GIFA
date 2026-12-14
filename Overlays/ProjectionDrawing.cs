using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Gifa.Overlays;

internal static class ProjectionText
{
    private static readonly Typeface Font = new(new FontFamily("Microsoft YaHei UI, Segoe UI"),
        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly SolidColorBrush Outline = Brush(Color.FromArgb(230, 0, 0, 0));
    private static readonly SolidColorBrush SubtitleBackground = Brush(Color.FromArgb(200, 10, 12, 15));

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static FormattedText Format(string text, double size, double pixelsPerDip) => new(text,
        CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight, Font, size, Brushes.White, pixelsPerDip);

    internal static DanmakuSprite? Sprite(DanmakuItem item, double size, double pixelsPerDip)
    {
        var label = Format(item.Text, size, pixelsPerDip);
        if (label.Extent <= 0) return null;

        var stroke = Math.Max(1, size * .06);
        var padding = stroke + 2;
        var left = Math.Min(0, label.OverhangLeading) - padding;
        var top = Math.Min(0, label.Height + label.OverhangAfter - label.Extent) - padding;
        var right = Math.Max(label.WidthIncludingTrailingWhitespace, label.Width - label.OverhangTrailing);
        var width = right - left + padding;
        var height = label.Height + Math.Max(0, label.OverhangAfter) - top + padding;
        var ratio = Math.Min(Math.Min(pixelsPerDip, 1.5),
            Math.Min(4095 / Math.Max(width, height), Math.Sqrt(120_000 / (width * height))));
        var pixelWidth = (int)Math.Ceiling(width * ratio);
        var pixelHeight = (int)Math.Ceiling(height * ratio);
        var origin = new Point(-left, -top);
        var shadow = new DrawingGroup();
        label.SetForegroundBrush(Outline);
        using (var text = shadow.Open()) text.DrawText(label, origin);
        shadow.Freeze();

        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var color = Color.FromRgb((byte)(item.Rgb >> 16), (byte)(item.Rgb >> 8), (byte)item.Rgb);
            var diagonal = stroke * .70710678;
            ReadOnlySpan<(double X, double Y)> offsets =
            [
                (stroke, 0), (-stroke, 0), (0, stroke), (0, -stroke),
                (diagonal, diagonal), (diagonal, -diagonal), (-diagonal, diagonal), (-diagonal, -diagonal)
            ];
            foreach (var offset in offsets)
            {
                context.PushTransform(new TranslateTransform(offset.X, offset.Y));
                context.DrawDrawing(shadow);
                context.Pop();
            }
            label.SetForegroundBrush(Brush(color));
            context.DrawText(label, origin);
        }
        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, ratio * 96, ratio * 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return new DanmakuSprite(bitmap, pixelWidth / ratio, pixelHeight / ratio);
    }

    internal static void DrawSubtitle(DrawingVisual visual, ProjectionArea area, string text)
    {
        var viewportWidth = area.LogicalWidth;
        var viewportHeight = area.LogicalHeight;
        var maxWidth = Math.Max(1, viewportWidth * .78 - 30);
        var label = Format(text, Math.Clamp(viewportWidth * .021, 18, 33), area.PixelsPerDip);
        label.MaxTextWidth = maxWidth;
        label.MaxTextHeight = Math.Max(1, viewportHeight - 19);
        label.MaxLineCount = 4;
        label.TextAlignment = TextAlignment.Center;
        label.Trimming = TextTrimming.CharacterEllipsis;
        var width = Math.Min(maxWidth, label.WidthIncludingTrailingWhitespace) + 30;
        var height = label.Height + 10;
        var top = Math.Max(0, viewportHeight - height - 9);
        using var context = visual.RenderOpen();
        context.DrawRoundedRectangle(SubtitleBackground, null,
            new Rect((viewportWidth - width) / 2, top, width, height), 6, 6);
        context.DrawText(label, new Point((viewportWidth - maxWidth) / 2, top + 4));
    }
}

internal sealed record DanmakuSprite(BitmapSource Image, double Width, double Height)
{
    internal int Pixels => Image.PixelWidth * Image.PixelHeight;
}

internal sealed class DanmakuSpriteCache
{
    internal const int EntryLimit = 256;
    internal const int PixelLimit = 3_000_000;
    private readonly Dictionary<SpriteKey, LinkedListNode<CacheEntry>> entries = new();
    private readonly LinkedList<CacheEntry> recency = new();
    private double fontSize;
    private double pixelsPerDip;

    internal int Count => entries.Count;
    internal int Pixels { get; private set; }

    internal void SetFont(double size, double dpi)
    {
        if (fontSize == size && pixelsPerDip == dpi) return;
        Clear();
        fontSize = size;
        pixelsPerDip = dpi;
    }

    internal bool TryGet(DanmakuItem item, ref int budget, out DanmakuSprite? sprite)
    {
        var key = new SpriteKey(item.Text, item.Rgb);
        if (entries.TryGetValue(key, out var node))
        {
            recency.Remove(node);
            recency.AddLast(node);
            sprite = node.Value.Sprite;
            return true;
        }
        sprite = null;
        if (budget <= 0) return false;
        budget--;
        sprite = ProjectionText.Sprite(item, fontSize, pixelsPerDip);
        var pixels = sprite?.Pixels ?? 0;
        while (recency.First is { } oldest && (entries.Count == EntryLimit || Pixels + pixels > PixelLimit))
        {
            Pixels -= oldest.Value.Sprite?.Pixels ?? 0;
            entries.Remove(oldest.Value.Key);
            recency.RemoveFirst();
        }
        entries.Add(key, recency.AddLast(new CacheEntry(key, sprite)));
        Pixels += pixels;
        return true;
    }

    internal void Clear()
    {
        entries.Clear();
        recency.Clear();
        Pixels = 0;
    }

    private readonly record struct SpriteKey(string Text, uint Rgb);
    private readonly record struct CacheEntry(SpriteKey Key, DanmakuSprite? Sprite);
}

internal sealed class DanmakuTrack
{
    private const int MaxActive = 60;
    private const int MaxBatch = 240;
    private const int NewSpritesPerFrame = 4;
    private const double SpriteBudgetMs = 4;
    private const double LookBack = 8;
    private readonly DanmakuSpriteCache cache = new();
    private readonly List<Active> active = new(MaxActive);
    private DanmakuItem[] items = [];
    private double[] lanes = [];
    private double width;
    private double height;
    private double laneStep;
    private double dpi;
    private double speed;
    private double speedFactor = 1;
    private double previousTime = double.NaN;
    private int cursor;

    internal bool HasItems => items.Length != 0;
    internal bool HasActive => active.Count != 0;
    internal IReadOnlyList<Active> Visible => active;
    internal double NextTime => cursor < items.Length ? items[cursor].Time : double.PositiveInfinity;
    internal double Width => width;
    internal double Speed => speed;
    internal int SceneVersion { get; private set; }
    internal int ResetVersion { get; private set; }

    internal double NextChangeTime()
    {
        var next = NextTime;
        foreach (var comment in active) next = Math.Min(next, comment.Until);
        return next;
    }

    internal void SetItems(DanmakuItem[] value)
    {
        items = value;
        Reset();
    }

    internal void SetLayout(ProjectionArea monitor, ProjectionArea strip, double scale)
    {
        var size = Math.Round(Math.Clamp(monitor.LogicalHeight * .024, 16, 30) * scale);
        var step = size * 1.35 + 5;
        var nextHeight = strip.LogicalHeight;
        var count = Math.Clamp((int)((nextHeight - 8) / step), 0, MaxActive);
        if (width == strip.LogicalWidth && laneStep == step && dpi == strip.PixelsPerDip)
        {
            if (height == nextHeight) return;
            height = nextHeight;
            var previousCount = lanes.Length;
            Array.Resize(ref lanes, count);
            if (count > previousCount) Array.Fill(lanes, double.NegativeInfinity, previousCount, count - previousCount);
            // Changing only coverage keeps comments in unaffected lanes scrolling in place.
            if (active.RemoveAll(comment => comment.Lane >= count || comment.Top + comment.Sprite.Height > height) > 0)
                SceneVersion++;
            return;
        }
        width = strip.LogicalWidth;
        height = nextHeight;
        laneStep = step;
        dpi = strip.PixelsPerDip;
        speed = Math.Max(110, width / 6.5) * speedFactor;
        lanes = new double[count];
        cache.SetFont(size, dpi);
        Reset();
    }

    internal void SetSpeedFactor(double factor, double time)
    {
        if (speedFactor == factor) return;
        var previousSpeed = speed;
        speedFactor = factor;
        speed = Math.Max(110, width / 6.5) * factor;
        Array.Fill(lanes, double.NegativeInfinity);
        for (var index = 0; index < active.Count; index++)
        {
            var comment = active[index];
            var start = time - (time - comment.Start) * previousSpeed / speed;
            active[index] = comment with { Start = start, Until = start + (width + comment.Sprite.Width) / speed };
            lanes[comment.Lane] = Math.Max(lanes[comment.Lane], start + (comment.Sprite.Width + 24) / speed);
        }
        SceneVersion++;
    }

    internal void Reset()
    {
        active.Clear();
        Array.Fill(lanes, double.NegativeInfinity);
        previousTime = double.NaN;
        cursor = 0;
        ResetVersion++;
        SceneVersion++;
    }

    internal void Release()
    {
        Reset();
        cache.Clear();
    }

    internal void Advance(double time)
    {
        var changed = false;
        var lookBack = LookBack / Math.Min(1, speedFactor);
        var end = Bound(time, upper: true);
        if (double.IsNaN(previousTime) || time < previousTime || time - previousTime > LookBack)
        {
            Reset();
            cursor = Math.Max(Bound(time - lookBack, upper: false), end - MaxBatch);
        }
        previousTime = time;
        for (var index = active.Count - 1; index >= 0; index--)
        {
            if (active[index].Until > time) continue;
            active.RemoveAt(index);
            changed = true;
        }

        cursor = Math.Max(cursor, end - MaxBatch);
        var budget = NewSpritesPerFrame;
        var startedAt = Stopwatch.GetTimestamp();
        while (cursor < end)
        {
            if (active.Count == MaxActive)
            {
                cursor = end;
                break;
            }
            var item = items[cursor];
            var lane = -1;
            if (time - item.Time <= lookBack)
            {
                for (var index = 0; index < lanes.Length; index++)
                {
                    if (lanes[index] > item.Time) continue;
                    lane = index;
                    break;
                }
            }
            if (lane < 0)
            {
                cursor++;
                continue;
            }
            var remaining = budget;
            if (!cache.TryGet(item, ref budget, out var sprite)) break;
            if (remaining != budget && Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds >= SpriteBudgetMs) budget = 0;
            var id = cursor++;
            if (sprite is null) continue;
            var until = item.Time + (width + sprite.Width) / speed;
            var top = 6 + lane * laneStep;
            if (until <= time || top + sprite.Height > height) continue;
            lanes[lane] = item.Time + (sprite.Width + 24) / speed;
            active.Add(new Active(id, item.Time, until, lane, top, sprite));
            changed = true;
        }
        if (changed) SceneVersion++;
    }

    private int Bound(double time, bool upper)
    {
        var first = 0;
        var last = items.Length;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            var itemTime = items[middle].Time;
            if (itemTime < time || upper && itemTime == time) first = middle + 1;
            else last = middle;
        }
        return first;
    }

    internal readonly record struct Active(int Id, double Start, double Until, int Lane, double Top, DanmakuSprite Sprite)
    {
        internal double LeftAt(DanmakuTrack track, double time) => track.Width - (time - Start) * track.Speed;
    }
}
