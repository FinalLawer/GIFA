using System.Buffers;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Gifa.Story;

internal sealed class DialogueDetector
{
    private static readonly Size HeaderSize = new(640, 135);
    private static readonly Size ChoiceSize = new(640, 980);
    private static readonly Rectangle InteractKeyArea = new(180, 240, 180, 560);
    private static readonly Rectangle DailyArea = new(360, 350, 1200, 530);
    private static readonly Rectangle DailyItemsArea = new(0, 0, DailyArea.Width, 370);
    private static readonly Rectangle DailyConfirmArea = new(180, 90, 840, 400);
    private static readonly Rectangle CollectArea = new(0, 720, 480, 360);
    private static readonly Rectangle RedispatchArea = new(960, 810, 480, 270);
    private readonly byte[] headerPixels = new byte[HeaderSize.Width * HeaderSize.Height];
    private readonly byte[] choicePixels = new byte[ChoiceSize.Width * ChoiceSize.Height];
    private readonly Point[] options = new Point[8];
    private readonly IconTemplate dialogue = new("disabled_ui.png", .86);
    private readonly IconTemplate interactKey = new("F.png", .86);
    private readonly IconTemplate exclamationIcon = new("icon_exclamation.png", .84);
    // The white speech bubble has the same mark in reverse contrast, without the gold ring.
    private readonly IconTemplate whiteExclamationIcon = new("icon_exclamation.png", .79, crop: new(8, 0, 11, 26), darkMark: true);
    private readonly IconTemplate optionIcon = new("icon_option.png", .84, border: 1);
    private readonly IconTemplate dailyIcon = new("icon_daily_reward.png", .84);
    private readonly IconTemplate expeditionIcon = new("icon_explore.png", .84);
    private readonly DialogueKeywords keywords = new();
    private readonly Lazy<TaskIcons> taskIcons = new(() => new());

    internal async Task<StoryAction?> Detect(StoryTarget target, bool dailyAvailable, bool expeditionAvailable)
    {
        var client = target.Client;
        // BetterGI's templates and search regions use a 1920 × 1080 reference.
        var scale = Math.Min(client.Width / 1920d, client.Height / 1080d);
        int Scaled(int value) => (int)Math.Round(value * scale);

        var headerArea = new Rectangle(client.Location, new(Scaled(HeaderSize.Width), Scaled(HeaderSize.Height)));
        using var headerImage = new Bitmap(HeaderSize.Width, HeaderSize.Height, PixelFormat.Format32bppRgb);
        Capture(headerArea, headerImage);
        var header = ReadGray(headerImage, headerPixels);
        if (dialogue.Find(header, new(Point.Empty, HeaderSize)) is not { } icon)
            return null;

        var iconOnScreen = new Point(client.Left + Scaled(icon.X), client.Top + Scaled(icon.Y));
        if (!StoryWindow.OwnsPoint(target, iconOnScreen))
            return null;

        var choiceArea = new Rectangle(client.Left + client.Width / 2, client.Top + Scaled(90),
            Scaled(ChoiceSize.Width), Scaled(ChoiceSize.Height));
        if (!StoryWindow.HasClearView(target, choiceArea))
            return null;

        using var choiceImage = new Bitmap(ChoiceSize.Width, ChoiceSize.Height, PixelFormat.Format32bppRgb);
        Capture(choiceArea, choiceImage);
        return await ReadChoices(choiceImage, choiceArea, scale, dailyAvailable, expeditionAvailable);
    }

    internal async Task<StoryAction?> ReadChoices(Bitmap choiceImage, Rectangle choiceArea, double scale,
        bool dailyAvailable, bool expeditionAvailable)
    {
        var choices = ReadGray(choiceImage, choicePixels);
        var choiceBounds = new Rectangle(Point.Empty, ChoiceSize);

        var optionCount = optionIcon.FindAll(choices, choiceBounds, options, 18);
        var iconBounds = choiceBounds;
        if (optionCount > 0)
        {
            // The option icons share a column. Do not match a task icon against characters to its right.
            var center = options[0].X;
            iconBounds.Intersect(new(center - 34, 0, 68, ChoiceSize.Height));
        }

        var daily = dailyIcon.Find(choices, iconBounds);
        if (dailyAvailable && daily is { } dailyChoice)
            return CreateChoice(choiceArea, dailyChoice, scale, StoryStep.DailyReward);

        var expedition = expeditionIcon.Find(choices, iconBounds);
        var quest = exclamationIcon.Find(choices, iconBounds);
        Point? whiteQuest = null;
        if (optionCount > 0)
        {
            var bubbleColumn = new Rectangle(options[0].X - 16, 0, 32, ChoiceSize.Height);
            bubbleColumn.Intersect(choiceBounds);
            whiteQuest = whiteExclamationIcon.Find(choices, bubbleColumn);
        }
        if (optionCount == 0 && daily is null && expedition is null && quest is null)
            return interactKey.Find(choices, InteractKeyArea) is not null
                ? new(StoryActionKind.Interact)
                : new(StoryActionKind.Advance);

        var candidates = new List<Choice>(optionCount + 4);
        AddCandidate(daily, StoryStep.DailyReward);
        AddCandidate(expedition, StoryStep.ExpeditionCollect);
        AddCandidate(quest, questChoice: true);
        AddCandidate(whiteQuest, questChoice: true);
        for (var i = 0; i < optionCount; i++)
            AddCandidate(options[i]);
        candidates.Sort((left, right) => left.Position.Y.CompareTo(right.Position.Y));

        var rows = candidates.Select(choice => choice.Step == StoryStep.Dialogue
            ? TextBounds(choice.Position)
            : Rectangle.Empty).ToArray();
        var labels = rows.Any(row => !row.IsEmpty) ? await keywords.Read(choiceImage, rows) : [];
        if (labels is null) return null;

        StoryAction? redispatch = null, questAction = null, orange = null, first = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var task = candidate.Step;
            if (task == StoryStep.Dialogue && i < labels.Length)
                task = labels[i];

            var action = CreateChoice(choiceArea, candidate.Position, scale, task);
            switch (task)
            {
                case StoryStep.DailyReward:
                    if (dailyAvailable) return action;
                    break;
                case StoryStep.ExpeditionCollect:
                    if (expeditionAvailable) redispatch ??= action;
                    break;
                case StoryStep.Dialogue when candidate.Quest:
                    questAction ??= action;
                    break;
                default:
                    first ??= action;
                    if (orange is null && candidates.Count > 1 && HasOrangeText(choiceImage, rows[i]))
                        orange = action;
                    break;
            }
        }
        return redispatch ?? questAction ?? orange ?? first;

        void AddCandidate(Point? position, StoryStep step = StoryStep.Dialogue, bool questChoice = false)
        {
            if (position is { } point &&
                !candidates.Any(choice => Math.Abs(choice.Position.Y - point.Y) < 18 &&
                    Math.Abs(choice.Position.X - point.X) < 36))
                candidates.Add(new(point, step, questChoice));
        }
    }

    internal StoryAction? DetectTask(StoryTarget target, StoryStep step)
    {
        if (step == StoryStep.ExpeditionExit)
            return new(StoryActionKind.Back);

        var region = step switch
        {
            StoryStep.DailyReward => DailyArea,
            StoryStep.DailyRewardItems => new Rectangle(DailyArea.Location, DailyItemsArea.Size),
            StoryStep.ExpeditionCollect => CollectArea,
            StoryStep.ExpeditionRedispatch => RedispatchArea,
            _ => throw new ArgumentOutOfRangeException(nameof(step))
        };
        var client = target.Client;
        var scale = Math.Min(client.Width / 1920d, client.Height / 1080d);
        int Scaled(int value) => (int)Math.Round(value * scale);
        var left = step == StoryStep.ExpeditionCollect
            ? client.Left : client.Left + (client.Width - Scaled(1920)) / 2;
        var top = step switch
        {
            StoryStep.ExpeditionCollect or StoryStep.ExpeditionRedispatch => client.Bottom - Scaled(1080),
            _ => client.Top + (client.Height - Scaled(1080)) / 2
        };
        var area = new Rectangle(left + Scaled(region.Left), top + Scaled(region.Top),
            Scaled(region.Width), Scaled(region.Height));
        if (!StoryWindow.HasClearView(target, area))
            return null;

        var pixels = ArrayPool<byte>.Shared.Rent(region.Width * region.Height);
        try
        {
            using var image = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppRgb);
            Capture(area, image);
            var frame = ReadGray(image, pixels);
            var icons = taskIcons.Value;
            var bounds = new Rectangle(Point.Empty, region.Size);
            if (step is StoryStep.DailyReward or StoryStep.DailyRewardItems)
            {
                if (icons.Primogem.Find(frame, DailyItemsArea).HasValue)
                    return new(StoryActionKind.Choose, new(client.Left + client.Width / 2, top + Scaled(900)));
                if (step == StoryStep.DailyReward && icons.Confirm.Find(frame, DailyConfirmArea) is { } confirm)
                    return CreateChoice(area, confirm, scale, StoryStep.DailyRewardItems);
                return null;
            }

            var (template, next) = step switch
            {
                StoryStep.ExpeditionCollect => (icons.Collect, StoryStep.ExpeditionRedispatch),
                _ => (icons.Redispatch, StoryStep.ExpeditionExit)
            };
            return template.Find(frame, bounds) is { } position ? CreateChoice(area, position, scale, next) : null;
        }
        finally { ArrayPool<byte>.Shared.Return(pixels); }
    }

    private static StoryAction CreateChoice(Rectangle area, Point choice, double scale, StoryStep next = StoryStep.Dialogue) =>
        new(StoryActionKind.Choose, new(area.Left + (int)Math.Round(choice.X * scale),
            area.Top + (int)Math.Round(choice.Y * scale)), next);

    private Rectangle TextBounds(Point option)
    {
        var left = Math.Min(ChoiceSize.Width, option.X + optionIcon.Size.Width / 2 + 8);
        var top = Math.Max(0, option.Y - 28);
        var bottom = Math.Min(ChoiceSize.Height, option.Y + 28);
        return new(left, top, ChoiceSize.Width - left, bottom - top);
    }

    private static bool HasOrangeText(Bitmap image, Rectangle area)
    {
        var (width, height) = (area.Width, area.Height);
        if (width <= 0 || height <= 0)
            return false;

        var required = Math.Max(24, width * height / 100);
        var orangeCount = 0;
        var data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var rowBytes = width * 4;
        var row = ArrayPool<byte>.Shared.Rent(rowBytes);
        try
        {
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, rowBytes);
                for (var offset = 0; offset < rowBytes; offset += 4)
                {
                    if (DialogueKeywords.IsOrangeText(row[offset + 2], row[offset + 1], row[offset]) && ++orangeCount >= required)
                        return true;
                }
            }
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(row);
            image.UnlockBits(data);
        }
    }

    private static void Capture(Rectangle screen, Bitmap reference)
    {
        using var source = screen.Size == reference.Size ? null : new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(source ?? reference))
            graphics.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
        if (source is null) return;

        using var scaled = Graphics.FromImage(reference);
        scaled.InterpolationMode = InterpolationMode.HighQualityBicubic;
        scaled.PixelOffsetMode = PixelOffsetMode.Half;
        scaled.DrawImage(source, new Rectangle(Point.Empty, reference.Size), new Rectangle(Point.Empty, source.Size), GraphicsUnit.Pixel);
    }

    private static GrayFrame ReadGray(Bitmap bitmap, byte[] gray)
    {
        var size = bitmap.Size;
        var data = bitmap.LockBits(new(Point.Empty, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var rowBytes = size.Width * 4;
        var row = ArrayPool<byte>.Shared.Rent(rowBytes);
        try
        {
            for (var y = 0; y < size.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, rowBytes);
                var rowStart = y * size.Width;
                for (var x = 0; x < size.Width; x++)
                {
                    var offset = x * 4;
                    var blue = row[offset];
                    var green = row[offset + 1];
                    var red = row[offset + 2];
                    gray[rowStart + x] = Luma(red, green, blue);
                }
            }
            return new(gray, size.Width);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(row);
            bitmap.UnlockBits(data);
        }
    }

    private static byte Luma(int red, int green, int blue) => (byte)((77 * red + 150 * green + 29 * blue) >> 8);

    private readonly record struct Choice(Point Position, StoryStep Step, bool Quest);
    private readonly record struct GrayFrame(byte[] Pixels, int Stride);

    private sealed class TaskIcons
    {
        internal readonly IconTemplate Primogem = new("primogem.png", .88);
        internal readonly IconTemplate Confirm = new("btn_black_confirm.png", .90);
        internal readonly IconTemplate Collect = new("collect.png", .88);
        internal readonly IconTemplate Redispatch = new("re.png", .88);
    }

    private sealed class IconTemplate
    {
        private readonly Size size;
        private readonly Sample[] samples;
        private readonly int[] contrastIndices;
        private readonly double comparison;
        private readonly double contrastFloor;
        private readonly bool darkMark;

        internal IconTemplate(string name, double threshold, int border = 0, Rectangle? crop = null, bool darkMark = false)
        {
            using var stream = typeof(IconTemplate).Assembly.GetManifestResourceStream("Gifa.Story." + name)
                ?? throw new InvalidOperationException("Missing dialogue icon " + name);
            using var source = new Bitmap(stream);
            using var glyph = crop is { } rectangle ? source.Clone(rectangle, PixelFormat.Format32bppArgb) : null;
            var image = glyph ?? source;
            this.darkMark = darkMark;
            size = image.Size;
            var gray = new byte[size.Width * size.Height];
            for (var y = 0; y < size.Height; y++)
                for (var x = 0; x < size.Width; x++)
                {
                    var pixel = image.GetPixel(x, y);
                    var luma = Luma(pixel.R, pixel.G, pixel.B);
                    gray[y * size.Width + x] = darkMark ? (byte)(255 - luma) : luma;
                }

            // Smooth sharp template edges to tolerate resampling at smaller game resolutions.
            int Pixel(int x, int y) => gray[Math.Clamp(y, 0, size.Height - 1) * size.Width + Math.Clamp(x, 0, size.Width - 1)];
            var step = (int)Math.Ceiling(Math.Sqrt(size.Width * size.Height / 144d));
            var pixels = new List<(int X, int Y, double Gray)>();
            for (var y = border; y < size.Height - border; y += step)
                for (var x = border; x < size.Width - border; x += step)
                {
                    if (image.GetPixel(x, y).A < 128) continue;
                    var center = 4 * Pixel(x, y);
                    var sides = 2 * (Pixel(x - 1, y) + Pixel(x + 1, y) + Pixel(x, y - 1) + Pixel(x, y + 1));
                    var corners = Pixel(x - 1, y - 1) + Pixel(x + 1, y - 1) + Pixel(x - 1, y + 1) + Pixel(x + 1, y + 1);
                    pixels.Add((x, y, (center + sides + corners) / 16d));
                }

            var mean = pixels.Average(pixel => pixel.Gray);
            samples = pixels.Select(pixel => new Sample(pixel.X, pixel.Y, pixel.Gray - mean)).ToArray();
            comparison = samples.Sum(sample => sample.Weight * sample.Weight) * threshold * threshold;

            var ranked = Enumerable.Range(0, pixels.Count).OrderBy(index => pixels[index].Gray).ToArray();
            contrastIndices = [ranked[^1], ranked[^2], ranked[0], ranked[1]];
            contrastFloor = .42 * (pixels[ranked[^1]].Gray + pixels[ranked[^2]].Gray -
                pixels[ranked[0]].Gray - pixels[ranked[1]].Gray);
        }

        internal Size Size => size;

        internal Point? Find(GrayFrame frame, Rectangle area)
        {
            Span<Point> match = stackalloc Point[1];
            return Scan(frame, area, match, 0) > 0 ? match[0] : null;
        }

        internal int FindAll(GrayFrame frame, Rectangle area, Span<Point> matches, int minimumVerticalSpacing) =>
            Scan(frame, area, matches, minimumVerticalSpacing);

        private int Scan(GrayFrame frame, Rectangle area, Span<Point> matches, int minimumVerticalSpacing)
        {
            if (matches.Length == 0)
                return 0;

            Span<int> offsets = stackalloc int[samples.Length];
            for (var i = 0; i < samples.Length; i++)
                offsets[i] = samples[i].Y * frame.Stride + samples[i].X;

            var pixels = frame.Pixels;
            var light1 = offsets[contrastIndices[0]];
            var light2 = offsets[contrastIndices[1]];
            var dark1 = offsets[contrastIndices[2]];
            var dark2 = offsets[contrastIndices[3]];
            var matchCount = 0;
            for (var y = area.Top; y <= area.Bottom - size.Height; y++)
            {
                for (var x = area.Left; x <= area.Right - size.Width; x++)
                {
                    var origin = y * frame.Stride + x;
                    var background = pixels[origin + light1] + pixels[origin + light2];
                    if (darkMark && background < 360) continue;
                    // Reject low-contrast candidates before computing normalized correlation.
                    if (background - pixels[origin + dark1] - pixels[origin + dark2] < contrastFloor) continue;
                    if (Matches(pixels, origin, offsets))
                    {
                        matches[matchCount++] = new(x + size.Width / 2, y + size.Height / 2);
                        if (minimumVerticalSpacing <= 0 || matchCount == matches.Length)
                            return matchCount;

                        y += minimumVerticalSpacing - 1;
                        break;
                    }
                }
            }
            return matchCount;
        }

        private bool Matches(byte[] pixels, int origin, ReadOnlySpan<int> offsets)
        {
            var sum = 0;
            var squared = 0;
            var dot = 0d;
            for (var i = 0; i < offsets.Length; i++)
            {
                var value = pixels[origin + offsets[i]];
                sum += value;
                squared += value * value;
                dot += value * samples[i].Weight;
            }
            var variance = squared - (double)sum * sum / offsets.Length;
            return variance > 0 && dot > 0 && dot * dot >= variance * comparison;
        }

        private readonly record struct Sample(int X, int Y, double Weight);
    }
}
